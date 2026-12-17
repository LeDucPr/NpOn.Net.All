using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.ServiceModel;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Options;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.Jwt.Interceptors;

/// <summary>
/// Server-side gRPC interceptor enforcing V3 fail-closed JWT validation, revocation checks,
/// <c>perm_ver</c> staleness rejection (<c>Unauthenticated</c> + <c>www-authenticate</c> trailer),
/// <see cref="InterServiceOnlyAttribute"/> S2S isolation, and <see cref="PermissionControllerAttribute"/> +
/// <see cref="PermissionRequiredAttribute"/> evaluation with zero per-call reflection.
/// </summary>
public sealed class GrpcPermissionAuthorizationInterceptor(
    ITokenRevocationCache revocationCache,
    IEdgePermissionEvaluator permissionEvaluator,
    IJwksKeyProvider jwksKeyProvider,
    IOptions<EdgeSecurityOptions> securityOptions,
    IOptions<InterServiceAuthOptions>? interServiceAuthOptions = null,
    ILogger<GrpcPermissionAuthorizationInterceptor>? logger = null) : Interceptor
{
    private sealed record GrpcMethodAuthMetadata(
        bool IsAllowAnonymous,
        bool IsInterServiceOnly,
        PermissionControllerAttribute? PermissionController,
        PermissionRequiredAttribute? PermissionRequired,
        string ControllerCode);

    private readonly ConcurrentDictionary<string, GrpcMethodAuthMetadata> _metadataCache =
        new(StringComparer.Ordinal);

    private readonly ILogger<GrpcPermissionAuthorizationInterceptor> _logger =
        logger ?? NullLogger<GrpcPermissionAuthorizationInterceptor>.Instance;

    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        await AuthorizeCallAsync(context).ConfigureAwait(false);
        return await continuation(request, context).ConfigureAwait(false);
    }

    public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context,
        ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        await AuthorizeCallAsync(context).ConfigureAwait(false);
        return await continuation(requestStream, context).ConfigureAwait(false);
    }

    public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        await AuthorizeCallAsync(context).ConfigureAwait(false);
        await continuation(request, responseStream, context).ConfigureAwait(false);
    }

    public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        await AuthorizeCallAsync(context).ConfigureAwait(false);
        await continuation(requestStream, responseStream, context).ConfigureAwait(false);
    }

    private async ValueTask AuthorizeCallAsync(ServerCallContext context)
    {
        HttpContext? httpContext = TryGetHttpContext(context);
        GrpcMethodAuthMetadata meta = ResolveMethodAuthMetadata(context, httpContext);

        if (meta.IsAllowAnonymous)
            return;

        if (meta.IsInterServiceOnly)
        {
            bool requireS2sAuth = interServiceAuthOptions?.Value.RequireAuth ?? true;
            bool s2sAuthenticated = !requireS2sAuth || (httpContext?.Items.ContainsKey("AuthMethod") == true);
            if (!s2sAuthenticated)
            {
                throw new RpcException(new Status(
                    StatusCode.Unauthenticated,
                    "Inter-service authentication is required."));
            }

            // Intentionally ignore any forwarded user Authorization header on [InterServiceOnly] RPCs.
            return;
        }

        string? authorizationHeader = ExtractAuthorizationHeader(context, httpContext);
        if (string.IsNullOrWhiteSpace(authorizationHeader) ||
            !authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated,
                "Authorization Bearer token is missing or malformed."));
        }

        EdgeSecurityOptions opts = securityOptions.Value;
        if (revocationCache.IsCapacityExceeded ||
            (opts.FailClosedOnStoreOutage &&
             (IsStoreOutage(opts) ||
              (await jwksKeyProvider.GetSigningKeysAsync(kid: null, context.CancellationToken).ConfigureAwait(false)).Count == 0)))
        {
            throw new RpcException(new Status(
                StatusCode.Unavailable,
                "Edge revocation or JWKS key store is unavailable, stale, or capacity exceeded."));
        }

        string token = authorizationHeader["Bearer ".Length..].Trim();
        (bool isValid, ClaimsPrincipal? claimsPrincipal) = await ContextService
            .ValidateTokenAsync(
                token,
                jwksKeyProvider,
                opts,
                _logger,
                validateLifetime: true,
                context.CancellationToken)
            .ConfigureAwait(false);

        if (!isValid || claimsPrincipal is null)
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated,
                "Invalid or expired token."));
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
            throw new RpcException(new Status(
                StatusCode.Unauthenticated,
                "Token is missing required V3 security claims."));
        }

        if (await revocationCache.IsRevokedAsync(sid, context.CancellationToken).ConfigureAwait(false) ||
            await revocationCache.IsRevokedAsync(jti, context.CancellationToken).ConfigureAwait(false) ||
            await revocationCache.IsAccountDisabledAsync(sub, context.CancellationToken).ConfigureAwait(false))
        {
            throw new RpcException(new Status(
                StatusCode.Unauthenticated,
                "Session or token has been revoked."));
        }

        if (await permissionEvaluator
                .IsPermissionVersionStaleAsync(sub, permVer, context.CancellationToken)
                .ConfigureAwait(false))
        {
            var trailers = new Metadata
            {
                { "www-authenticate", TokenValidationMiddleware.StalePermissionVersionWwwAuthenticate }
            };
            throw new RpcException(
                new Status(StatusCode.Unauthenticated, "Token permission version is stale."),
                trailers);
        }

        if (httpContext is not null)
        {
            httpContext.User = claimsPrincipal;
        }

        if (meta.PermissionController is not null)
        {
            if (meta.PermissionRequired is null || string.IsNullOrWhiteSpace(meta.ControllerCode))
            {
                throw new RpcException(new Status(
                    StatusCode.PermissionDenied,
                    "Endpoint permission metadata is incomplete."));
            }

            long permissionMask = 0;
            string? rawPermission = claimsPrincipal.FindFirst(SecurityClaimConstants.PermissionBitmaskClaim)?.Value;
            if (!string.IsNullOrWhiteSpace(rawPermission))
            {
                long.TryParse(rawPermission, NumberStyles.Integer, CultureInfo.InvariantCulture, out permissionMask);
            }

            bool authorized = await permissionEvaluator.IsAuthorizedAsync(
                sub,
                permissionMask,
                meta.PermissionController.PermissionMask,
                meta.PermissionRequired.PermissionMask,
                meta.ControllerCode,
                permVer,
                context.CancellationToken).ConfigureAwait(false);

            if (!authorized)
            {
                throw new RpcException(new Status(
                    StatusCode.PermissionDenied,
                    $"Access denied for '{meta.ControllerCode}'."));
            }
        }
    }

    private GrpcMethodAuthMetadata ResolveMethodAuthMetadata(ServerCallContext context, HttpContext? httpContext)
    {
        if (_metadataCache.TryGetValue(context.Method, out GrpcMethodAuthMetadata? cached))
            return cached;

        Endpoint? endpoint = httpContext?.GetEndpoint();
        if (endpoint is null)
        {
            return new GrpcMethodAuthMetadata(
                IsAllowAnonymous: false,
                IsInterServiceOnly: false,
                PermissionController: null,
                PermissionRequired: null,
                ControllerCode: string.Empty);
        }

        return _metadataCache.GetOrAdd(context.Method, _ => BuildMethodAuthMetadata(context.Method, endpoint));
    }

    private static GrpcMethodAuthMetadata BuildMethodAuthMetadata(string fullMethodPath, Endpoint endpoint)
    {
        bool isAllowAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
        bool isInterServiceOnly = endpoint.Metadata.GetMetadata<InterServiceOnlyAttribute>() is not null;
        PermissionControllerAttribute? permissionController = endpoint.Metadata
            .GetOrderedMetadata<PermissionControllerAttribute>()
            .LastOrDefault();
        PermissionRequiredAttribute? permissionRequired = endpoint.Metadata
            .GetOrderedMetadata<PermissionRequiredAttribute>()
            .LastOrDefault();

        GrpcMethodMetadata? grpcMeta = endpoint.Metadata.GetMetadata<GrpcMethodMetadata>();
        Type? serviceType = grpcMeta?.ServiceType;
        string methodName = grpcMeta?.Method.Name ?? ExtractMethodNameFromPath(fullMethodPath);
        string canonicalMethodName = methodName;

        if (serviceType is not null && !string.IsNullOrWhiteSpace(methodName))
        {
            MethodInfo? implMethod = ResolveImplementationMethod(serviceType, methodName);
            MethodInfo? contractMethod = ResolveContractMethod(serviceType, implMethod, methodName);
            if (implMethod is not null)
                canonicalMethodName = implMethod.Name;

            isAllowAnonymous |= HasAttribute<IAllowAnonymous>(implMethod, serviceType, contractMethod);
            isInterServiceOnly |= HasAttribute<InterServiceOnlyAttribute>(implMethod, serviceType, contractMethod);
            permissionController ??= FindMostSpecificAttribute<PermissionControllerAttribute>(
                implMethod,
                serviceType,
                contractMethod);
            permissionRequired ??= FindMostSpecificAttribute<PermissionRequiredAttribute>(
                implMethod,
                serviceType,
                contractMethod);
        }

        string controllerCode = serviceType is not null && !string.IsNullOrWhiteSpace(canonicalMethodName)
            ? PermissionControllerCodeFormatter.Format(serviceType, canonicalMethodName)
            : string.Empty;

        return new GrpcMethodAuthMetadata(
            isAllowAnonymous,
            isInterServiceOnly,
            permissionController,
            permissionRequired,
            controllerCode);
    }

    private static bool HasAttribute<TAttr>(
        MethodInfo? implMethod,
        Type serviceType,
        MethodInfo? contractMethod) where TAttr : class
    {
        if (implMethod?.GetCustomAttributes(inherit: true).OfType<TAttr>().Any() == true)
            return true;
        if (serviceType.GetCustomAttributes(inherit: true).OfType<TAttr>().Any())
            return true;
        if (contractMethod?.GetCustomAttributes(inherit: true).OfType<TAttr>().Any() == true)
            return true;
        return contractMethod?.DeclaringType?.GetCustomAttributes(inherit: true).OfType<TAttr>().Any() == true;
    }

    private static TAttr? FindMostSpecificAttribute<TAttr>(
        MethodInfo? implMethod,
        Type serviceType,
        MethodInfo? contractMethod) where TAttr : Attribute
    {
        return implMethod?.GetCustomAttribute<TAttr>(inherit: true)
               ?? serviceType.GetCustomAttribute<TAttr>(inherit: true)
               ?? contractMethod?.GetCustomAttribute<TAttr>(inherit: true)
               ?? contractMethod?.DeclaringType?.GetCustomAttribute<TAttr>(inherit: true);
    }

    private static MethodInfo? ResolveImplementationMethod(Type serviceType, string methodName)
    {
        foreach (MethodInfo method in serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (string.Equals(method.Name, methodName, StringComparison.Ordinal))
                return method;
        }

        if (methodName.EndsWith("Async", StringComparison.Ordinal))
            return null;

        string asyncName = $"{methodName}Async";
        foreach (MethodInfo method in serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (string.Equals(method.Name, asyncName, StringComparison.Ordinal))
                return method;
        }

        return null;
    }

    private static MethodInfo? ResolveContractMethod(
        Type serviceType,
        MethodInfo? implMethod,
        string methodName)
    {
        foreach (Type iface in serviceType.GetInterfaces())
        {
            if (iface.GetCustomAttribute<ServiceContractAttribute>(inherit: true) is null)
                continue;

            InterfaceMapping map = serviceType.GetInterfaceMap(iface);
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                MethodInfo ifaceMethod = map.InterfaceMethods[i];
                MethodInfo targetMethod = map.TargetMethods[i];
                if (implMethod is not null && targetMethod == implMethod)
                    return ifaceMethod;
                if (string.Equals(ifaceMethod.Name, methodName, StringComparison.Ordinal) ||
                    string.Equals(ifaceMethod.Name, $"{methodName}Async", StringComparison.Ordinal))
                {
                    return ifaceMethod;
                }
            }
        }

        return null;
    }

    private static string ExtractMethodNameFromPath(string fullMethodPath)
    {
        if (string.IsNullOrWhiteSpace(fullMethodPath))
            return string.Empty;

        int lastSlash = fullMethodPath.LastIndexOf('/');
        return lastSlash >= 0 && lastSlash + 1 < fullMethodPath.Length
            ? fullMethodPath[(lastSlash + 1)..]
            : fullMethodPath;
    }

    private static string? ExtractAuthorizationHeader(ServerCallContext context, HttpContext? httpContext)
    {
        foreach (Metadata.Entry entry in context.RequestHeaders)
        {
            if (!entry.IsBinary &&
                entry.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(entry.Value))
            {
                return entry.Value;
            }
        }

        return httpContext?.Request.Headers.Authorization.FirstOrDefault();
    }

    private static HttpContext? TryGetHttpContext(ServerCallContext context)
    {
        try
        {
            return context.GetHttpContext();
        }
        catch
        {
            return null;
        }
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
}
