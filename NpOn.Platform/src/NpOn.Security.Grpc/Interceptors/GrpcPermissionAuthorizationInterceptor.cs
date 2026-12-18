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
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.Grpc.Interceptors;

/// <summary>
/// Server-side gRPC interceptor enforcing V3 fail-closed JWT validation, revocation checks,
/// <c>perm_ver</c> staleness rejection (<c>Unauthenticated</c> + <c>www-authenticate</c> trailer),
/// <see cref="InterServiceOnlyAttribute"/> S2S isolation, and <see cref="PermissionControllerAttribute"/> +
/// optional <see cref="PermissionRequiredAttribute"/> evaluation with zero per-call reflection.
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
            bool s2sAuthenticated = !requireS2sAuth ||
                                    (httpContext?.Items.ContainsKey(GrpcAuthHttpContextKeys.AuthMethod) == true);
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
        bool hasSigningKeys = jwksKeyProvider.HasCachedSigningKeys;
        if (!hasSigningKeys && opts.FailClosedOnStoreOutage)
        {
            hasSigningKeys = (await jwksKeyProvider
                .GetSigningKeysAsync(kid: null, context.CancellationToken)
                .ConfigureAwait(false)).Count > 0;
        }

        if (revocationCache.IsCapacityExceeded ||
            (opts.FailClosedOnStoreOutage && (IsStoreOutage(opts) || !hasSigningKeys)))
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
            if (string.IsNullOrWhiteSpace(meta.ControllerCode))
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

            long actionPermissionMask = meta.PermissionRequired?.PermissionMask ?? 0L;

            bool authorized = await permissionEvaluator.IsAuthorizedAsync(
                sub,
                permissionMask,
                meta.PermissionController.PermissionMask,
                actionPermissionMask,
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
        GrpcMethodMetadata? grpcMeta = endpoint.Metadata.GetMetadata<GrpcMethodMetadata>();
        Type? serviceType = grpcMeta?.ServiceType;
        string rawMethodName = grpcMeta?.Method.Name ?? ExtractMethodNameFromPath(fullMethodPath);

        MethodInfo? implMethod = null;
        MethodInfo? contractMethod = null;
        if (serviceType is not null && !string.IsNullOrWhiteSpace(rawMethodName))
        {
            (contractMethod, implMethod) = ResolveContractAndImplementationMethods(serviceType, rawMethodName);
        }

        PermissionControllerAttribute? methodPermCtrl =
            implMethod?.GetCustomAttribute<PermissionControllerAttribute>(inherit: true)
            ?? contractMethod?.GetCustomAttribute<PermissionControllerAttribute>(inherit: true);
        PermissionRequiredAttribute? methodPermReq =
            implMethod?.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true)
            ?? contractMethod?.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true);
        bool methodInterServiceOnly =
            HasMemberAttribute<InterServiceOnlyAttribute>(implMethod)
            || HasMemberAttribute<InterServiceOnlyAttribute>(contractMethod);
        bool methodAuthorize =
            HasMemberAttribute<IAuthorizeData>(implMethod)
            || HasMemberAttribute<IAuthorizeData>(contractMethod);
        bool methodAllowAnonymous =
            HasMemberAttribute<IAllowAnonymous>(implMethod)
            || HasMemberAttribute<IAllowAnonymous>(contractMethod);

        PermissionControllerAttribute? typePermCtrl =
            serviceType?.GetCustomAttribute<PermissionControllerAttribute>(inherit: true)
            ?? contractMethod?.DeclaringType?.GetCustomAttribute<PermissionControllerAttribute>(inherit: true);
        PermissionRequiredAttribute? typePermReq =
            serviceType?.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true)
            ?? contractMethod?.DeclaringType?.GetCustomAttribute<PermissionRequiredAttribute>(inherit: true);
        bool typeInterServiceOnly =
            HasMemberAttribute<InterServiceOnlyAttribute>(serviceType)
            || HasMemberAttribute<InterServiceOnlyAttribute>(contractMethod?.DeclaringType);
        bool typeAllowAnonymous =
            HasMemberAttribute<IAllowAnonymous>(serviceType)
            || HasMemberAttribute<IAllowAnonymous>(contractMethod?.DeclaringType);

        // Precedence: method-level security attributes ([PermissionController]/[PermissionRequired]/[InterServiceOnly]/[Authorize])
        // ALWAYS override class-level [AllowAnonymous]; method-level [AllowAnonymous] overrides class-level security.
        bool hasMethodSecurity = methodPermCtrl is not null || methodPermReq is not null || methodInterServiceOnly || methodAuthorize;

        bool isAllowAnonymous;
        bool isInterServiceOnly;
        if (methodAllowAnonymous && !hasMethodSecurity)
        {
            isAllowAnonymous = true;
            isInterServiceOnly = false;
        }
        else if (hasMethodSecurity)
        {
            isAllowAnonymous = false;
            isInterServiceOnly = methodInterServiceOnly;
        }
        else if (serviceType is not null)
        {
            isAllowAnonymous = typeAllowAnonymous;
            isInterServiceOnly = !isAllowAnonymous && typeInterServiceOnly;
        }
        else
        {
            isAllowAnonymous = ResolveEndpointMetadataAllowAnonymous(endpoint);
            isInterServiceOnly = !isAllowAnonymous && endpoint.Metadata.GetMetadata<InterServiceOnlyAttribute>() is not null;
        }

        PermissionControllerAttribute? permissionController = methodPermCtrl
            ?? typePermCtrl
            ?? endpoint.Metadata.GetOrderedMetadata<PermissionControllerAttribute>().LastOrDefault();

        PermissionRequiredAttribute? permissionRequired = methodPermReq
            ?? typePermReq
            ?? endpoint.Metadata.GetOrderedMetadata<PermissionRequiredAttribute>().LastOrDefault();

        string? operationContractName = contractMethod?.GetCustomAttribute<OperationContractAttribute>(inherit: true)?.Name;
        string canonicalMethodName = PermissionControllerCodeFormatter.ResolveGrpcOperationName(
            operationContractName,
            implMethod,
            contractMethod,
            rawMethodName);

        string controllerCode;
        if (!string.IsNullOrWhiteSpace(permissionController?.Code))
        {
            controllerCode = permissionController.Code.Trim();
        }
        else if (serviceType is not null && !string.IsNullOrWhiteSpace(canonicalMethodName))
        {
            controllerCode = PermissionControllerCodeFormatter.Format(permissionController, serviceType, canonicalMethodName);
        }
        else
        {
            controllerCode = string.Empty;
        }

        return new GrpcMethodAuthMetadata(
            isAllowAnonymous,
            isInterServiceOnly,
            permissionController,
            permissionRequired,
            controllerCode);
    }

    private static bool ResolveEndpointMetadataAllowAnonymous(Endpoint endpoint)
    {
        bool anonymous = false;
        foreach (object item in endpoint.Metadata)
        {
            if (item is IAllowAnonymous)
                anonymous = true;
            else if (item is PermissionControllerAttribute or PermissionRequiredAttribute or InterServiceOnlyAttribute or IAuthorizeData)
                anonymous = false;
        }

        return anonymous;
    }

    private static bool HasMemberAttribute<TAttr>(MemberInfo? member) where TAttr : class
        => member?.GetCustomAttributes(inherit: true).OfType<TAttr>().Any() == true;

    private static (MethodInfo? ContractMethod, MethodInfo? ImplMethod) ResolveContractAndImplementationMethods(
        Type serviceType,
        string methodName)
    {
        string asyncCandidate = methodName.EndsWith("Async", StringComparison.Ordinal)
            ? methodName
            : $"{methodName}Async";

        foreach (Type iface in serviceType.GetInterfaces())
        {
            if (iface.GetCustomAttribute<ServiceContractAttribute>(inherit: true) is null)
                continue;

            InterfaceMapping map = serviceType.GetInterfaceMap(iface);
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                MethodInfo ifaceMethod = map.InterfaceMethods[i];
                MethodInfo targetMethod = map.TargetMethods[i];
                OperationContractAttribute? opContract = ifaceMethod.GetCustomAttribute<OperationContractAttribute>(inherit: true);
                if (opContract is null)
                    continue;

                if (!string.IsNullOrWhiteSpace(opContract.Name) &&
                    string.Equals(opContract.Name.Trim(), methodName, StringComparison.Ordinal))
                {
                    return (ifaceMethod, targetMethod);
                }

                if (string.Equals(ifaceMethod.Name, methodName, StringComparison.Ordinal) ||
                    string.Equals(ifaceMethod.Name, asyncCandidate, StringComparison.Ordinal) ||
                    string.Equals(targetMethod.Name, methodName, StringComparison.Ordinal) ||
                    string.Equals(targetMethod.Name, asyncCandidate, StringComparison.Ordinal))
                {
                    return (ifaceMethod, targetMethod);
                }
            }
        }

        MethodInfo? fallbackImpl = ResolveImplementationMethod(serviceType, methodName);
        return (null, fallbackImpl);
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
