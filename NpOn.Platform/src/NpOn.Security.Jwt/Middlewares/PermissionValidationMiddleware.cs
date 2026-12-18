using System.Globalization;
using System.Security.Claims;
using Common.Extensions.NpOn.CommonMode;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Net.Http.Headers;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.Jwt.Middlewares;

/// <summary>
/// Enforces controller-level bitwise permissions, <c>perm_ver</c> freshness (401 + <c>WWW-Authenticate</c>),
/// and per-account overrides (403) via <see cref="IEdgePermissionEvaluator"/> with zero per-request gRPC calls.
/// Consistent with <c>GrpcPermissionAuthorizationInterceptor</c> and <c>PermissionCatalogSyncService</c>:
/// <see cref="PermissionRequiredAttribute"/> is an optional action-level refinement (omitted equals <c>0L</c> extra action mask).
/// </summary>
public sealed class PermissionValidationMiddleware(
    RequestDelegate next,
    IEdgePermissionEvaluator permissionEvaluator)
{
    private static readonly object ExecutedContextKey = new();

    public async Task InvokeAsync(HttpContext context, ContextService contextService)
    {
        if (context.Items.ContainsKey(ExecutedContextKey))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Items[ExecutedContextKey] = true;

        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint == null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (TokenValidationMiddleware.IsEndpointEffectivelyAnonymous(endpoint))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var identity = context.User.Identity as ClaimsIdentity;
        string? rawPermVer = identity?.FindFirst(SecurityClaimConstants.PermissionVersionClaim)?.Value;
        if (!long.TryParse(rawPermVer, NumberStyles.Integer, CultureInfo.InvariantCulture, out long permVer))
        {
            permVer = 0;
        }

        string accountId = contextService.GetAccountIdAsString().AsDefaultString();
        if (!context.Items.ContainsKey(TokenValidationMiddleware.PermissionVersionValidatedKey))
        {
            if (await permissionEvaluator
                    .IsPermissionVersionStaleAsync(accountId, permVer, context.RequestAborted)
                    .ConfigureAwait(false))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers[HeaderNames.WWWAuthenticate] =
                    TokenValidationMiddleware.StalePermissionVersionWwwAuthenticate;
                return;
            }

            context.Items[TokenValidationMiddleware.PermissionVersionValidatedKey] = true;
        }

        PermissionControllerAttribute? permissionControllerAttribute = endpoint.Metadata
            .OfType<PermissionControllerAttribute>()
            .LastOrDefault();
        if (permissionControllerAttribute == null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        string? rawPermission = identity?.FindFirst(SecurityClaimConstants.PermissionBitmaskClaim)?.Value;
        long permissionMask = 0;
        if (!string.IsNullOrWhiteSpace(rawPermission))
        {
            long.TryParse(rawPermission, NumberStyles.Integer, CultureInfo.InvariantCulture, out permissionMask);
        }

        PermissionRequiredAttribute? pmsRequired = endpoint.Metadata
            .OfType<PermissionRequiredAttribute>()
            .LastOrDefault();
        long actionPermissionMask = pmsRequired?.PermissionMask ?? 0L;

        string? accessControllerCode;
        if (!string.IsNullOrWhiteSpace(permissionControllerAttribute.Code))
        {
            accessControllerCode = permissionControllerAttribute.Code.Trim();
        }
        else
        {
            ControllerActionDescriptor? cad = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
            if (cad == null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            string? hostCode = cad.ControllerTypeInfo.Assembly.GetName().Name;
            string controller = cad.RouteValues.TryGetValue("controller", out string? routeController) &&
                                !string.IsNullOrWhiteSpace(routeController)
                ? routeController
                : PermissionControllerCodeFormatter.FormatControllerOrServiceName(cad.ControllerTypeInfo);
            string? action = cad.RouteValues.TryGetValue("action", out string? routeAction) &&
                             !string.IsNullOrWhiteSpace(routeAction)
                ? routeAction
                : cad.MethodInfo?.Name;

            if (string.IsNullOrWhiteSpace(hostCode) ||
                string.IsNullOrWhiteSpace(controller) ||
                string.IsNullOrWhiteSpace(action))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            accessControllerCode = PermissionControllerCodeFormatter.Format(
                permissionControllerAttribute,
                hostCode,
                controller,
                action);
        }

        bool isAuthorized = await permissionEvaluator.IsAuthorizedAsync(
            accountId,
            permissionMask,
            permissionControllerAttribute.PermissionMask,
            actionPermissionMask,
            accessControllerCode,
            permVer,
            context.RequestAborted).ConfigureAwait(false);

        if (isAuthorized)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
    }
}

public static class PermissionValidationMiddlewareExtensions
{
    public static IApplicationBuilder UsePermissionValidation(this IApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseMiddleware<PermissionValidationMiddleware>();
    }
}
