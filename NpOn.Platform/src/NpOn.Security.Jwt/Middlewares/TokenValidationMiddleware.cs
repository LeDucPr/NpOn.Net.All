using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.Jwt.Middlewares;

/// <summary>
/// Fail-Closed Edge JWT validation middleware:
/// - Rejects missing/malformed/invalid tokens with 401 Unauthorized.
/// - Returns 503 Service Unavailable when the L1 revocation store is unhydrated, capacity-exceeded, or stale beyond <see cref="EdgeSecurityOptions.MaxStaleWindowSeconds"/> (when <see cref="EdgeSecurityOptions.FailClosedOnStoreOutage"/> is true).
/// - Enforces standard V3 claims (<c>sub</c>, <c>sid</c>, <c>jti</c>, <c>perm_ver</c>), checks <see cref="ITokenRevocationCache"/> for revoked sessions/JTIs and disabled accounts (401),
///   and rejects stale <c>perm_ver</c> tokens with 401 Unauthorized + <c>WWW-Authenticate</c> so clients refresh tokens.
/// </summary>
public sealed class TokenValidationMiddleware
{
    public const string StalePermissionVersionWwwAuthenticate =
        "Bearer error=\"invalid_token\", error_description=\"permission_version_stale\"";

    private static readonly object ExecutedContextKey = new();
    internal static readonly object PermissionVersionValidatedKey = new();

    private readonly RequestDelegate _next;
    private readonly ITokenRevocationCache _revocationCache;
    private readonly IOptions<EdgeSecurityOptions> _securityOptions;
    private readonly IEdgePermissionEvaluator? _permissionEvaluator;

    /// <summary>
    /// SemVer 3.0.0 compatible 3-argument constructor forwarding to the full constructor.
    /// </summary>
    public TokenValidationMiddleware(
        RequestDelegate next,
        ITokenRevocationCache revocationCache,
        IOptions<EdgeSecurityOptions> securityOptions)
        : this(next, revocationCache, securityOptions, permissionEvaluator: null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public TokenValidationMiddleware(
        RequestDelegate next,
        ITokenRevocationCache revocationCache,
        IOptions<EdgeSecurityOptions> securityOptions,
        IEdgePermissionEvaluator? permissionEvaluator = null)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _revocationCache = revocationCache ?? throw new ArgumentNullException(nameof(revocationCache));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _permissionEvaluator = permissionEvaluator;
    }

    public async Task InvokeAsync(HttpContext context, ContextService contextService)
    {
        if (context.Items.ContainsKey(ExecutedContextKey))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        context.Items[ExecutedContextKey] = true;

        Endpoint? endpoint = context.GetEndpoint();
        if (IsEndpointEffectivelyAnonymous(endpoint))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        EdgeSecurityOptions opts = _securityOptions.Value;
        PathString path = context.Request.Path;

        if (MatchesAnyPrefix(path, opts.AnonymousPathPrefixes) ||
            MatchesAnyPrefix(path, opts.PublicDownloadPrefixes))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        string? authorizationHeader = context.Request.Headers[HeaderNames.Authorization];
        if (string.IsNullOrEmpty(authorizationHeader) ||
            !authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Authorization header is missing or malformed.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (_revocationCache.IsCapacityExceeded ||
            (opts.FailClosedOnStoreOutage &&
             (IsStoreOutage(opts) || !await contextService.HasSigningKeysAsync(context.RequestAborted).ConfigureAwait(false))))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsync(
                    "Edge revocation or JWKS key store is unavailable, stale, or capacity exceeded.",
                    context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        string token = authorizationHeader["Bearer ".Length..].Trim();
        (bool isValid, ClaimsPrincipal? claimsPrincipal) = await contextService
            .ValidateTokenAsync(token, context.RequestAborted)
            .ConfigureAwait(false);

        if (!isValid || claimsPrincipal is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Invalid or expired token.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        string? sub = claimsPrincipal.FindFirst(SecurityClaimConstants.SubClaim)?.Value
                      ?? claimsPrincipal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        string? sid = claimsPrincipal.FindFirst(SecurityClaimConstants.SessionIdClaim)?.Value;
        string? jti = claimsPrincipal.FindFirst(SecurityClaimConstants.JwtIdClaim)?.Value;
        string? permVerRaw = claimsPrincipal.FindFirst(SecurityClaimConstants.PermissionVersionClaim)?.Value;

        if (string.IsNullOrWhiteSpace(sub) ||
            string.IsNullOrWhiteSpace(sid) ||
            string.IsNullOrWhiteSpace(jti) ||
            string.IsNullOrWhiteSpace(permVerRaw) ||
            !long.TryParse(permVerRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long permVer) ||
            permVer < 0)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Token is missing required V3 security claims.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (await _revocationCache.IsRevokedAsync(sid, context.RequestAborted).ConfigureAwait(false) ||
            await _revocationCache.IsRevokedAsync(jti, context.RequestAborted).ConfigureAwait(false) ||
            await _revocationCache.IsAccountDisabledAsync(sub, context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Session or token has been revoked.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (_permissionEvaluator is not null)
        {
            if (await _permissionEvaluator.IsPermissionVersionStaleAsync(sub, permVer, context.RequestAborted).ConfigureAwait(false))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers[HeaderNames.WWWAuthenticate] = StalePermissionVersionWwwAuthenticate;
                await context.Response.WriteAsync("Token permission version is stale.", context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }

            context.Items[PermissionVersionValidatedKey] = true;
        }

        context.User = claimsPrincipal;
        await _next(context).ConfigureAwait(false);
    }

    internal static bool IsEndpointEffectivelyAnonymous(Endpoint? endpoint)
    {
        if (endpoint is null)
            return false;

        ControllerActionDescriptor? cad = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
        if (cad?.MethodInfo is not null)
        {
            if (cad.MethodInfo.GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Any())
                return true;

            if (cad.MethodInfo.GetCustomAttribute<PermissionControllerAttribute>(inherit: true) is not null ||
                cad.MethodInfo.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true) is not null ||
                cad.MethodInfo.GetCustomAttributes(inherit: true).OfType<IAuthorizeData>().Any())
            {
                return false;
            }
        }

        // For synthetic/minimal endpoints, inspect ordered metadata: later method-level security overrides earlier class-level AllowAnonymous.
        bool anonymous = false;
        foreach (object item in endpoint.Metadata)
        {
            if (item is IAllowAnonymous)
            {
                anonymous = true;
            }
            else if (item is PermissionControllerAttribute or PermissionRequiredAttribute or IAuthorizeData)
            {
                anonymous = false;
            }
        }

        return anonymous;
    }

    private bool IsStoreOutage(EdgeSecurityOptions opts)
    {
        if (!_revocationCache.IsHydrated)
            return true;

        DateTimeOffset? lastSynced = _revocationCache.LastSyncedUtc;
        if (!lastSynced.HasValue)
            return true;

        double elapsedSeconds = (DateTimeOffset.UtcNow - lastSynced.Value).TotalSeconds;
        return elapsedSeconds > Math.Max(1, opts.MaxStaleWindowSeconds);
    }

    private static bool MatchesAnyPrefix(PathString path, string[]? prefixes)
    {
        if (prefixes is not { Length: > 0 })
            return false;

        foreach (string prefix in prefixes)
        {
            if (!string.IsNullOrWhiteSpace(prefix) &&
                path.StartsWithSegments(prefix.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

public static class TokenValidationMiddlewareExtensions
{
    public static IApplicationBuilder UseTokenValidation(this IApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseMiddleware<TokenValidationMiddleware>();
    }
}
