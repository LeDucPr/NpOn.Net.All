using System.Globalization;
using System.Net;
using System.Security.Claims;
using Common.Extensions.NpOn.CommonMode;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.Jwt.Services;

/// <summary>
/// Request-scoped HTTP security context providing authenticated user metadata, asymmetric JWKS JWT validation,
/// trusted client IP extraction (via ForwardedHeaders RemoteIpAddress), and controller-action code formatting.
/// </summary>
public class ContextService(
    ILogger<ContextService> logger,
    IHttpContextAccessor? httpContextAccessor,
    IJwksKeyProvider jwksKeyProvider,
    IOptions<EdgeSecurityOptions> edgeSecurityOptions)
{
    private static readonly JsonWebTokenHandler TokenHandler = new();

    private static readonly string[] AllowedAsymmetricAlgorithms =
    [
        SecurityAlgorithms.EcdsaSha256,
        SecurityAlgorithms.RsaSha256
    ];

    /// <summary>
    /// Bug 3 Fix: Reads only <see cref="ConnectionInfo.RemoteIpAddress"/> populated by ASP.NET Core
    /// <c>UseForwardedHeaders()</c> with configured <c>KnownProxies</c>/<c>KnownNetworks</c>, never raw <c>X-FORWARDED-FOR</c>.
    /// </summary>
    public string GetIp()
    {
        try
        {
            IPAddress? remoteIp = httpContextAccessor?.HttpContext?.Connection.RemoteIpAddress;
            if (remoteIp is null)
                return string.Empty;

            if (remoteIp.IsIPv4MappedToIPv6)
                remoteIp = remoteIp.MapToIPv4();

            string ip = remoteIp.ToString();
            return string.Equals(ip, "::1", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : ip;
        }
        catch
        {
            return string.Empty;
        }
    }

    public string? GetAccountIdAsString()
    {
        ClaimsPrincipal? user = httpContextAccessor?.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
            return null;

        return (user.FindFirst(SecurityClaimConstants.SubClaim)?.Value
                ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value)
            .AsDefaultString();
    }

    public Guid? GetAccountIdAsGuid() => GetAccountIdAsString().AsDefaultGuid();

    public string? GetSessionKey() =>
        httpContextAccessor?.HttpContext?.User.FindFirst(SecurityClaimConstants.SessionIdClaim)?.Value;

    public string? GetJwtId() =>
        httpContextAccessor?.HttpContext?.User.FindFirst(SecurityClaimConstants.JwtIdClaim)?.Value;

    public AuthenticatedUserInfo? UserInfo()
    {
        ClaimsPrincipal? user = httpContextAccessor?.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
            return null;

        string? sessionId = GetSessionKey();
        string? accountId = GetAccountIdAsString();
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(accountId))
            return null;

        long permissionMask = 0;
        string? rawPermission = user.FindFirst(SecurityClaimConstants.PermissionBitmaskClaim)?.Value;
        if (!string.IsNullOrWhiteSpace(rawPermission))
            long.TryParse(rawPermission, NumberStyles.Integer, CultureInfo.InvariantCulture, out permissionMask);

        long permissionVersion = 0;
        string? rawPermVer = user.FindFirst(SecurityClaimConstants.PermissionVersionClaim)?.Value;
        if (!string.IsNullOrWhiteSpace(rawPermVer))
            long.TryParse(rawPermVer, NumberStyles.Integer, CultureInfo.InvariantCulture, out permissionVersion);

        return new AuthenticatedUserInfo
        {
            AccountId = accountId,
            UserName = user.FindFirst(SecurityClaimConstants.UniqueNameClaim)?.Value ?? string.Empty,
            AuthType = user.FindFirst(SecurityClaimConstants.AuthTypeClaim)?.Value.AsDefaultInt()
                       ?? SecurityClaimConstants.DefaultWebAppAuthType,
            LoginType = user.FindFirst(SecurityClaimConstants.LoginTypeClaim)?.Value.AsDefaultInt()
                        ?? SecurityClaimConstants.DefaultLoginType,
            Permission = permissionMask,
            PermissionVersion = permissionVersion,
            SessionId = sessionId,
            JwtId = GetJwtId() ?? string.Empty,
            TokenStatus = SecurityClaimConstants.ActiveTokenStatus
        };
    }

    public AuthenticatedUserInfo UserInfoRequired()
    {
        return UserInfo()
               ?? throw new UnauthorizedAccessException("Authenticated user context is missing or incomplete.");
    }

    public ValueTask<(bool IsValid, ClaimsPrincipal? Principal)> ValidateTokenAsync(
        string token,
        CancellationToken cancellationToken = default) =>
        ValidateTokenAsync(token, jwksKeyProvider, edgeSecurityOptions.Value, logger, validateLifetime: true, cancellationToken);

    public ValueTask<(bool IsValid, ClaimsPrincipal? Principal)> TryValidateTokenIgnoringLifetimeAsync(
        string token,
        CancellationToken cancellationToken = default) =>
        ValidateTokenAsync(token, jwksKeyProvider, edgeSecurityOptions.Value, logger, validateLifetime: false, cancellationToken);

    public async ValueTask<bool> HasSigningKeysAsync(CancellationToken cancellationToken = default)
    {
        if (jwksKeyProvider.HasCachedSigningKeys)
            return true;

        IReadOnlyCollection<SecurityKey> keys = await jwksKeyProvider
            .GetSigningKeysAsync(kid: null, cancellationToken)
            .ConfigureAwait(false);
        return keys.Count > 0;
    }

    public static ValueTask<(bool IsValid, ClaimsPrincipal? Principal)> ValidateTokenAsync(
        string token,
        IJwksKeyProvider jwksKeyProvider,
        EdgeSecurityOptions opts,
        ILogger? logger = null,
        bool validateLifetime = true,
        CancellationToken cancellationToken = default) =>
        ValidateTokenInternalAsync(token, jwksKeyProvider, opts, logger, validateLifetime, cancellationToken);

    public bool ValidateToken(string token, out ClaimsPrincipal? claimsPrincipal)
    {
        (bool isValid, ClaimsPrincipal? principal) = ValidateTokenAsync(
                token, jwksKeyProvider, edgeSecurityOptions.Value, logger, validateLifetime: true, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();
        claimsPrincipal = principal;
        return isValid;
    }

    public bool TryValidateTokenIgnoringLifetime(string token, out ClaimsPrincipal? claimsPrincipal)
    {
        (bool isValid, ClaimsPrincipal? principal) = ValidateTokenAsync(
                token, jwksKeyProvider, edgeSecurityOptions.Value, logger, validateLifetime: false, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();
        claimsPrincipal = principal;
        return isValid;
    }

    private static async ValueTask<(bool IsValid, ClaimsPrincipal? Principal)> ValidateTokenInternalAsync(
        string token,
        IJwksKeyProvider jwksKeyProvider,
        EdgeSecurityOptions opts,
        ILogger? logger,
        bool validateLifetime,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return (false, null);
        }

        try
        {
            string? kid = null;
            if (TokenHandler.CanReadToken(token))
            {
                JsonWebToken jwt = TokenHandler.ReadJsonWebToken(token);
                kid = jwt.Kid;
            }

            IReadOnlyCollection<SecurityKey> keys = await jwksKeyProvider
                .GetSigningKeysAsync(kid, cancellationToken)
                .ConfigureAwait(false);

            if (keys.Count == 0)
            {
                return (false, null);
            }

            TokenValidationParameters validationParameters = BuildValidationParameters(opts, keys, validateLifetime);

            TokenValidationResult result = await TokenHandler
                .ValidateTokenAsync(token, validationParameters)
                .ConfigureAwait(false);

            if (!result.IsValid || result.ClaimsIdentity is null)
            {
                if (result.Exception != null)
                {
                    logger?.LogWarning(result.Exception, "JWT validation failed: {Message}", result.Exception.Message);
                }

                return (false, null);
            }

            return (true, new ClaimsPrincipal(result.ClaimsIdentity));
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "JWT validation exception: {Message}", exception.Message);
            return (false, null);
        }
    }

    internal static TokenValidationParameters BuildValidationParameters(
        EdgeSecurityOptions opts,
        IEnumerable<SecurityKey>? signingKeys,
        bool validateLifetime)
    {
        var issuers = new List<string>();
        if (!string.IsNullOrWhiteSpace(opts.Issuer))
            issuers.Add(opts.Issuer);
        if (opts.ValidIssuers is { Length: > 0 })
            issuers.AddRange(opts.ValidIssuers.Where(static x => !string.IsNullOrWhiteSpace(x)));

        var audiences = new List<string>();
        if (!string.IsNullOrWhiteSpace(opts.Audience))
            audiences.Add(opts.Audience);
        if (opts.ValidAudiences is { Length: > 0 })
            audiences.AddRange(opts.ValidAudiences.Where(static x => !string.IsNullOrWhiteSpace(x)));

        return new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = signingKeys,
            ValidAlgorithms = AllowedAsymmetricAlgorithms,
            ValidateIssuer = issuers.Count > 0,
            ValidIssuers = issuers.Count > 0 ? issuers : null,
            ValidateAudience = audiences.Count > 0,
            ValidAudiences = audiences.Count > 0 ? audiences : null,
            ValidateLifetime = validateLifetime,
            ClockSkew = TimeSpan.FromSeconds(Math.Max(0, opts.ClockSkewSeconds))
        };
    }

    public string RefererUrl()
    {
        if (httpContextAccessor?.HttpContext?.Request is null)
            return string.Empty;

        return httpContextAccessor.HttpContext.Request.GetTypedHeaders().Referer?.OriginalString ?? string.Empty;
    }

    public string LanguageId
    {
        get
        {
            string? lang = httpContextAccessor?.HttpContext?.Request.Headers[SecurityClaimConstants.HeaderLanguage]
                .AsDefaultString();
            return string.IsNullOrEmpty(lang) ? SecurityClaimConstants.DefaultLang : lang;
        }
    }

    public string ClientId =>
        httpContextAccessor?.HttpContext?.Request.Headers[SecurityClaimConstants.SessionIdClaim].AsDefaultString()
        ?? string.Empty;

    public void Set404()
    {
        if (httpContextAccessor?.HttpContext != null)
            httpContextAccessor.HttpContext.Response.StatusCode = (int)HttpStatusCode.NotFound;
    }

    public HttpRequest Request() =>
        httpContextAccessor?.HttpContext?.Request
        ?? throw new InvalidOperationException("No active HttpContext is available.");

    public HttpResponse Response() =>
        httpContextAccessor?.HttpContext?.Response
        ?? throw new InvalidOperationException("No active HttpContext is available.");

    public string GenControllerCodeFormula(string hostCode, string controller, string action) =>
        PermissionControllerCodeFormatter.Format(hostCode, controller, action);
}
