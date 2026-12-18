using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.ServiceModel;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NpOn.Grpc.Contracts;

namespace NpOn.Grpc.Interceptors;

/// <summary>
/// Cached per-operation contract evolution metadata resolved once on first invocation (zero reflection on hot path).
/// </summary>
public sealed record GrpcOperationVersionMetadata
{
    internal GrpcOperationVersionMetadata(
        string serviceName,
        string methodName,
        string version,
        bool deprecated,
        string? replacementOperation,
        string? sunsetDate)
    {
        ServiceName = serviceName;
        MethodName = methodName;
        Version = version;
        Deprecated = deprecated;
        ReplacementOperation = replacementOperation;
        SunsetDate = sunsetDate;
        MetricTags =
        [
            new KeyValuePair<string, object?>("grpc.service", serviceName),
            new KeyValuePair<string, object?>("grpc.method", methodName),
            new KeyValuePair<string, object?>("contract.version", version),
            new KeyValuePair<string, object?>("contract.deprecated", deprecated ? "true" : "false")
        ];
    }

    public string ServiceName { get; }
    public string MethodName { get; }
    public string Version { get; }
    public bool Deprecated { get; }
    public string? ReplacementOperation { get; }
    public string? SunsetDate { get; }

    internal KeyValuePair<string, object?>[] MetricTags { get; }
}

/// <summary>
/// Server-side gRPC interceptor that emits OpenTelemetry counter <c>npon_grpc_operation_calls_total</c>
/// tagged with contract version and deprecation status, and appends non-breaking deprecation headers/trailers
/// (<c>x-grpc-deprecated-operation</c>, <c>x-grpc-sunset-replacement</c>) so operators can verify
/// zero traffic before executing Step 3 (Contract) of Expand-and-Contract.
/// </summary>
public sealed partial class GrpcContractVersionTelemetryInterceptor : Interceptor, IDisposable
{
    public const string MeterName = "NpOn.Grpc.ContractEvolution";
    public const string OperationCallsCounterName = "npon_grpc_operation_calls_total";
    public const string DeprecatedOperationHeaderName = "x-grpc-deprecated-operation";
    public const string SunsetReplacementHeaderName = "x-grpc-sunset-replacement";
    public const string SunsetDateHeaderName = "x-grpc-sunset-date";
    public const string UnversionedLabel = "unversioned";

    private readonly ILogger<GrpcContractVersionTelemetryInterceptor> _logger;
    private readonly Meter? _ownedMeter;
    private readonly Counter<long> _callsCounter;
    private readonly ConcurrentDictionary<string, GrpcOperationVersionMetadata> _metadataCache = new(StringComparer.Ordinal);

    [ActivatorUtilitiesConstructor]
    public GrpcContractVersionTelemetryInterceptor(
        ILogger<GrpcContractVersionTelemetryInterceptor>? logger = null,
        IMeterFactory? meterFactory = null)
    {
        _logger = logger ?? NullLogger<GrpcContractVersionTelemetryInterceptor>.Instance;

        Meter meter;
        if (meterFactory is not null)
        {
            meter = meterFactory.Create(MeterName, "1.0.0");
            _ownedMeter = null;
        }
        else
        {
            meter = new Meter(MeterName, "1.0.0");
            _ownedMeter = meter;
        }

        _callsCounter = meter.CreateCounter<long>(
            OperationCallsCounterName,
            unit: "{call}",
            description: "Total gRPC operation calls tagged by contract version and deprecation status for Expand-and-Contract zero-traffic gating.");
    }

    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        GrpcOperationVersionMetadata metadata = RecordInvocation(context);
        if (!metadata.Deprecated)
            return continuation(request, context);

        return HandleDeprecatedUnaryAsync(request, context, metadata, continuation);
    }

    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context,
        ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        GrpcOperationVersionMetadata metadata = RecordInvocation(context);
        if (!metadata.Deprecated)
            return continuation(requestStream, context);

        return HandleDeprecatedClientStreamingAsync(requestStream, context, metadata, continuation);
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        GrpcOperationVersionMetadata metadata = RecordInvocation(context);
        if (!metadata.Deprecated)
            return continuation(request, responseStream, context);

        return HandleDeprecatedServerStreamingAsync(request, responseStream, context, metadata, continuation);
    }

    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        GrpcOperationVersionMetadata metadata = RecordInvocation(context);
        if (!metadata.Deprecated)
            return continuation(requestStream, responseStream, context);

        return HandleDeprecatedDuplexStreamingAsync(requestStream, responseStream, context, metadata, continuation);
    }

    public void Dispose() => _ownedMeter?.Dispose();

    internal GrpcOperationVersionMetadata ResolveMetadata(ServerCallContext context)
    {
        string fullMethodPath = context.Method ?? string.Empty;
        if (_metadataCache.TryGetValue(fullMethodPath, out GrpcOperationVersionMetadata? cached))
            return cached;

        Endpoint? endpoint = TryGetHttpContext(context)?.GetEndpoint();
        return _metadataCache.GetOrAdd(
            fullMethodPath,
            static (methodPath, ep) => BuildMetadata(methodPath, ep),
            endpoint);
    }

    private GrpcOperationVersionMetadata RecordInvocation(ServerCallContext context)
    {
        GrpcOperationVersionMetadata metadata = ResolveMetadata(context);
        _callsCounter.Add(1, metadata.MetricTags);
        return metadata;
    }

    private async Task<TResponse> HandleDeprecatedUnaryAsync<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        GrpcOperationVersionMetadata metadata,
        UnaryServerMethod<TRequest, TResponse> continuation)
        where TRequest : class
        where TResponse : class
    {
        await EmitDeprecationTelemetryAsync(context, metadata).ConfigureAwait(false);
        return await continuation(request, context).ConfigureAwait(false);
    }

    private async Task<TResponse> HandleDeprecatedClientStreamingAsync<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context,
        GrpcOperationVersionMetadata metadata,
        ClientStreamingServerMethod<TRequest, TResponse> continuation)
        where TRequest : class
        where TResponse : class
    {
        await EmitDeprecationTelemetryAsync(context, metadata).ConfigureAwait(false);
        return await continuation(requestStream, context).ConfigureAwait(false);
    }

    private async Task HandleDeprecatedServerStreamingAsync<TRequest, TResponse>(
        TRequest request,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        GrpcOperationVersionMetadata metadata,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
        where TRequest : class
        where TResponse : class
    {
        await EmitDeprecationTelemetryAsync(context, metadata).ConfigureAwait(false);
        await continuation(request, responseStream, context).ConfigureAwait(false);
    }

    private async Task HandleDeprecatedDuplexStreamingAsync<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        GrpcOperationVersionMetadata metadata,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
        where TRequest : class
        where TResponse : class
    {
        await EmitDeprecationTelemetryAsync(context, metadata).ConfigureAwait(false);
        await continuation(requestStream, responseStream, context).ConfigureAwait(false);
    }

    private Task EmitDeprecationTelemetryAsync(ServerCallContext context, GrpcOperationVersionMetadata metadata)
    {
        LogDeprecatedOperationInvoked(
            _logger,
            metadata.ServiceName,
            metadata.MethodName,
            metadata.Version,
            metadata.ReplacementOperation ?? "none",
            metadata.SunsetDate ?? "unspecified");

        return WriteDeprecatedMetadataAsync(context, metadata);
    }

    private static async Task WriteDeprecatedMetadataAsync(
        ServerCallContext context,
        GrpcOperationVersionMetadata metadata)
    {
        EnsureResponseTrailer(context.ResponseTrailers, DeprecatedOperationHeaderName, "true");
        if (!string.IsNullOrWhiteSpace(metadata.ReplacementOperation))
            EnsureResponseTrailer(context.ResponseTrailers, SunsetReplacementHeaderName, metadata.ReplacementOperation);
        if (!string.IsNullOrWhiteSpace(metadata.SunsetDate))
            EnsureResponseTrailer(context.ResponseTrailers, SunsetDateHeaderName, metadata.SunsetDate);

        HttpContext? httpContext = TryGetHttpContext(context);
        if (httpContext?.Response.HasStarted == true)
            return;

        var headers = new Metadata
        {
            { DeprecatedOperationHeaderName, "true" }
        };
        if (!string.IsNullOrWhiteSpace(metadata.ReplacementOperation))
            headers.Add(SunsetReplacementHeaderName, metadata.ReplacementOperation);
        if (!string.IsNullOrWhiteSpace(metadata.SunsetDate))
            headers.Add(SunsetDateHeaderName, metadata.SunsetDate);

        try
        {
            await context.WriteResponseHeadersAsync(headers).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Headers may already be started by upstream middleware; trailers remain populated.
        }
    }

    private static void EnsureResponseTrailer(Metadata trailers, string key, string value)
    {
        for (int i = 0; i < trailers.Count; i++)
        {
            if (string.Equals(trailers[i].Key, key, StringComparison.OrdinalIgnoreCase))
                return;
        }

        trailers.Add(key, value);
    }

    private static GrpcOperationVersionMetadata BuildMetadata(string fullMethodPath, Endpoint? endpoint)
    {
        (string parsedService, string parsedMethod) = ParseMethodPath(fullMethodPath);

        if (endpoint is null)
        {
            return new GrpcOperationVersionMetadata(
                parsedService,
                parsedMethod,
                UnversionedLabel,
                deprecated: false,
                replacementOperation: null,
                sunsetDate: null);
        }

        GrpcMethodMetadata? grpcMeta = endpoint.Metadata.GetMetadata<GrpcMethodMetadata>();
        string serviceName = !string.IsNullOrWhiteSpace(grpcMeta?.Method.ServiceName)
            ? grpcMeta.Method.ServiceName
            : parsedService;
        string methodName = !string.IsNullOrWhiteSpace(grpcMeta?.Method.Name)
            ? grpcMeta.Method.Name
            : parsedMethod;

        Type? serviceType = grpcMeta?.ServiceType;
        MethodInfo? endpointMethodInfo = endpoint.Metadata.GetMetadata<MethodInfo>();
        (MethodInfo? contractMethod, MethodInfo? implMethod) = serviceType is not null
            ? ResolveContractAndImplementationMethods(serviceType, serviceName, methodName)
            : (null, endpointMethodInfo);

        implMethod ??= endpointMethodInfo;

        GrpcOperationVersionAttribute? methodVersionAttr =
            implMethod?.GetCustomAttribute<GrpcOperationVersionAttribute>(inherit: true)
            ?? contractMethod?.GetCustomAttribute<GrpcOperationVersionAttribute>(inherit: true);

        GrpcOperationVersionAttribute? typeVersionAttr =
            contractMethod?.DeclaringType?.GetCustomAttribute<GrpcOperationVersionAttribute>(inherit: true)
            ?? serviceType?.GetCustomAttribute<GrpcOperationVersionAttribute>(inherit: true);

        GrpcOperationVersionAttribute? directEndpointAttr =
            endpoint.Metadata.GetOrderedMetadata<GrpcOperationVersionAttribute>().LastOrDefault();

        ObsoleteAttribute? methodObsolete =
            implMethod?.GetCustomAttribute<ObsoleteAttribute>(inherit: true)
            ?? contractMethod?.GetCustomAttribute<ObsoleteAttribute>(inherit: true);

        ObsoleteAttribute? typeObsolete =
            contractMethod?.DeclaringType?.GetCustomAttribute<ObsoleteAttribute>(inherit: true)
            ?? serviceType?.GetCustomAttribute<ObsoleteAttribute>(inherit: true);

        ObsoleteAttribute? endpointObsolete = endpoint.Metadata.GetMetadata<ObsoleteAttribute>();

        GrpcOperationVersionAttribute? effectiveVersionAttr =
            methodVersionAttr ?? typeVersionAttr ?? directEndpointAttr;

        string version = !string.IsNullOrWhiteSpace(effectiveVersionAttr?.Version)
            ? effectiveVersionAttr.Version
            : UnversionedLabel;

        bool deprecated =
            (methodVersionAttr is not null
                ? methodVersionAttr.Deprecated
                : typeVersionAttr?.Deprecated ?? directEndpointAttr?.Deprecated ?? false)
            || methodObsolete is not null
            || typeObsolete is not null
            || endpointObsolete is not null;

        string? replacement =
            methodVersionAttr?.ReplacementOperation
            ?? typeVersionAttr?.ReplacementOperation
            ?? directEndpointAttr?.ReplacementOperation;

        string? sunsetDate =
            methodVersionAttr?.SunsetDate
            ?? typeVersionAttr?.SunsetDate
            ?? directEndpointAttr?.SunsetDate;

        return new GrpcOperationVersionMetadata(
            serviceName,
            methodName,
            version,
            deprecated,
            string.IsNullOrWhiteSpace(replacement) ? null : replacement.Trim(),
            string.IsNullOrWhiteSpace(sunsetDate) ? null : sunsetDate.Trim());
    }

    private static (MethodInfo? ContractMethod, MethodInfo? ImplMethod) ResolveContractAndImplementationMethods(
        Type serviceType,
        string serviceName,
        string methodName)
    {
        MethodInfo? fallbackContract = null;
        MethodInfo? fallbackImpl = null;

        foreach (Type iface in serviceType.GetInterfaces())
        {
            ServiceContractAttribute? serviceContract = iface.GetCustomAttribute<ServiceContractAttribute>(inherit: true);
            if (serviceContract is null)
                continue;

            string ifaceServiceName = !string.IsNullOrWhiteSpace(serviceContract.Name)
                ? serviceContract.Name.Trim()
                : iface.FullName ?? iface.Name;
            bool exactServiceMatch = string.Equals(ifaceServiceName, serviceName, StringComparison.Ordinal);

            InterfaceMapping map = serviceType.GetInterfaceMap(iface);
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                MethodInfo ifaceMethod = map.InterfaceMethods[i];
                MethodInfo targetMethod = map.TargetMethods[i];
                OperationContractAttribute? opContract = ifaceMethod.GetCustomAttribute<OperationContractAttribute>(inherit: true);
                if (opContract is null)
                    continue;

                if (IsOperationMatch(ifaceMethod, targetMethod, opContract, methodName))
                {
                    if (exactServiceMatch)
                        return (ifaceMethod, targetMethod);

                    fallbackContract ??= ifaceMethod;
                    fallbackImpl ??= targetMethod;
                }
            }
        }

        if (fallbackContract is not null || fallbackImpl is not null)
            return (fallbackContract, fallbackImpl);

        return (null, ResolveImplementationMethod(serviceType, methodName));
    }

    private static bool IsOperationMatch(
        MethodInfo ifaceMethod,
        MethodInfo targetMethod,
        OperationContractAttribute opContract,
        string methodName)
    {
        if (!string.IsNullOrWhiteSpace(opContract.Name))
            return string.Equals(opContract.Name.Trim(), methodName, StringComparison.Ordinal);

        string asyncCandidate = methodName.EndsWith("Async", StringComparison.Ordinal)
            ? methodName
            : $"{methodName}Async";

        return string.Equals(ifaceMethod.Name, methodName, StringComparison.Ordinal)
            || string.Equals(ifaceMethod.Name, asyncCandidate, StringComparison.Ordinal)
            || string.Equals(StripAsyncSuffix(ifaceMethod.Name), methodName, StringComparison.Ordinal)
            || string.Equals(targetMethod.Name, methodName, StringComparison.Ordinal)
            || string.Equals(targetMethod.Name, asyncCandidate, StringComparison.Ordinal);
    }

    private static string StripAsyncSuffix(string name) =>
        name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5
            ? name[..^5]
            : name;

    private static MethodInfo? ResolveImplementationMethod(Type serviceType, string methodName)
    {
        string asyncCandidate = methodName.EndsWith("Async", StringComparison.Ordinal)
            ? methodName
            : $"{methodName}Async";

        foreach (MethodInfo method in serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (string.Equals(method.Name, methodName, StringComparison.Ordinal))
                return method;
        }

        foreach (MethodInfo method in serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (string.Equals(method.Name, asyncCandidate, StringComparison.Ordinal))
                return method;
        }

        return null;
    }

    private static (string ServiceName, string MethodName) ParseMethodPath(string fullMethodPath)
    {
        if (string.IsNullOrWhiteSpace(fullMethodPath))
            return ("unknown", "unknown");

        ReadOnlySpan<char> span = fullMethodPath.AsSpan().Trim('/');
        int slashIdx = span.IndexOf('/');
        if (slashIdx <= 0 || slashIdx + 1 >= span.Length)
            return ("unknown", span.Length > 0 ? span.ToString() : "unknown");

        return (span[..slashIdx].ToString(), span[(slashIdx + 1)..].ToString());
    }

    private static HttpContext? TryGetHttpContext(ServerCallContext context)
    {
        try
        {
            HttpContext? httpContext = context.GetHttpContext();
            if (httpContext is not null)
                return httpContext;
        }
        catch
        {
            // Mock ServerCallContext implementations without HttpContextServerCallContext may throw.
        }

        return context.UserState.TryGetValue("__HttpContext", out object? userStateHttpContext)
            ? userStateHttpContext as HttpContext
            : null;
    }

    [LoggerMessage(
        EventId = 4101,
        Level = LogLevel.Warning,
        Message = "[GRPC DEPRECATED OPERATION] '{GrpcService}/{GrpcMethod}' (contract.version={ContractVersion}, replacement={ReplacementOperation}, sunset={SunsetDate}) was invoked; migrate callers before Step 3 (Contract).")]
    private static partial void LogDeprecatedOperationInvoked(
        ILogger logger,
        string grpcService,
        string grpcMethod,
        string contractVersion,
        string replacementOperation,
        string sunsetDate);
}
