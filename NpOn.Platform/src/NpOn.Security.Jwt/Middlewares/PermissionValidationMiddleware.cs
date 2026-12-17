using System.Globalization;
using System.Security.Claims;
using Common.Extensions.NpOn.CommonMode;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.Jwt.Middlewares;

/// <summary>
/// Enforces controller-level bitwise permissions, <c>perm_ver</c> freshness, and per-account overrides
/// via <see cref="IEdgePermissionEvaluator"/> with zero per-request gRPC calls.
/// </summary>
public sealed class PermissionValidationMiddleware(
    RequestDelegate next,
    IEdgePermissionEvaluator permissionEvaluator)
{
    private const string ExecutedContextKey = "__NpOn_PermissionValidationExecuted";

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

        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        PermissionControllerAttribute? permissionControllerAttribute = endpoint.Metadata
            .OfType<PermissionControllerAttribute>()
            .FirstOrDefault();
        if (permissionControllerAttribute == null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var identity = context.User.Identity as ClaimsIdentity;
        string? rawPermission = identity?.FindFirst(SecurityClaimConstants.PermissionBitmaskClaim)?.Value;
        long permissionMask = 0;
        if (!string.IsNullOrWhiteSpace(rawPermission))
        {
            long.TryParse(rawPermission, NumberStyles.Integer, CultureInfo.InvariantCulture, out permissionMask);
        }

        string? rawPermVer = identity?.FindFirst(SecurityClaimConstants.PermissionVersionClaim)?.Value;
        if (!long.TryParse(rawPermVer, NumberStyles.Integer, CultureInfo.InvariantCulture, out long permVer))
        {
            permVer = 0;
        }

        PermissionRequiredAttribute? pmsRequired = endpoint.Metadata
            .OfType<PermissionRequiredAttribute>()
            .FirstOrDefault();
        if (pmsRequired == null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        ControllerActionDescriptor? cad = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
        string? hostCode = cad?.ControllerTypeInfo.Assembly.GetName().Name;
        string? controller = null;
        string? action = null;
        if (cad != null)
        {
            cad.RouteValues.TryGetValue("controller", out controller);
            cad.RouteValues.TryGetValue("action", out action);
        }

        if (string.IsNullOrWhiteSpace(hostCode) ||
            string.IsNullOrWhiteSpace(controller) ||
            string.IsNullOrWhiteSpace(action))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        string accountId = contextService.GetAccountIdAsString().AsDefaultString();
        string accessControllerCode = contextService.GenControllerCodeFormula(hostCode, controller, action);

        bool isAuthorized = await permissionEvaluator.IsAuthorizedAsync(
            accountId,
            permissionMask,
            permissionControllerAttribute.PermissionMask,
            pmsRequired.PermissionMask,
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
