using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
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
public sealed class TokenValidationMiddleware(
    RequestDelegate next,
    ITokenRevocationCache revocationCache,
    IOptions<EdgeSecurityOptions> securityOptions,
    IEdgePermissionEvaluator? permissionEvaluator = null)
{
    public const string StalePermissionVersionWwwAuthenticate =
        "Bearer error=\"invalid_token\", error_description=\"permission_version_stale\"";

    private const string ExecutedContextKey = "__NpOn_TokenValidationExecuted";

    public async Task InvokeAsync(HttpContext context, ContextService contextService)
    {
        if (context.Items.ContainsKey(ExecutedContextKey))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Items[ExecutedContextKey] = true;

        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        EdgeSecurityOptions opts = securityOptions.Value;
        PathString path = context.Request.Path;

        if (path.StartsWithSegments("/healthz", StringComparison.OrdinalIgnoreCase) ||
            MatchesAnyPrefix(path, opts.AnonymousPathPrefixes) ||
            MatchesAnyPrefix(path, opts.PublicDownloadPrefixes))
        {
            await next(context).ConfigureAwait(false);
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

        if (revocationCache.IsCapacityExceeded ||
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

        if (await revocationCache.IsRevokedAsync(sid, context.RequestAborted).ConfigureAwait(false) ||
            await revocationCache.IsRevokedAsync(jti, context.RequestAborted).ConfigureAwait(false) ||
            await revocationCache.IsAccountDisabledAsync(sub, context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Session or token has been revoked.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (permissionEvaluator is not null &&
            await permissionEvaluator.IsPermissionVersionStaleAsync(sub, permVer, context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers[HeaderNames.WWWAuthenticate] = StalePermissionVersionWwwAuthenticate;
            await context.Response.WriteAsync("Token permission version is stale.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        context.User = claimsPrincipal;
        await next(context).ConfigureAwait(false);
    }

    private bool IsStoreOutage(EdgeSecurityOptions opts)
    {
        if (!revocationCache.IsHydrated)
            return true;

        DateTimeOffset? lastSynced = revocationCache.LastSyncedUtc;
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
