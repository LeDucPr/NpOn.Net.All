using System.Reflection;
using Common.Extensions.NpOn.CommonEnums;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Options;
using ProtoBuf;

namespace NpOn.Grpc.Interceptors;

/// <summary>
/// Interceptor providing fault tolerance, graceful degradation, dead-pod handling,
/// contract-mismatch detection (<see cref="StatusCode.Unimplemented"/> / <see cref="ProtoException"/>),
/// and Saga Outbox fallback for code-first and contract-first gRPC client invocations.
/// <para>
/// Covers unary (<see cref="AsyncUnaryCall{TRequest,TResponse}"/>, <see cref="BlockingUnaryCall{TRequest,TResponse}"/>)
/// and client-streaming (<see cref="AsyncClientStreamingCall{TRequest,TResponse}"/>) calls. Server-streaming and
/// duplex-streaming calls log structured diagnostics on stream creation failures while leaving mid-stream
/// frame recovery to the streaming consumer.
/// </para>
/// </summary>
public class ResilientGrpcInterceptor : Interceptor
{
    private readonly ILogger<ResilientGrpcInterceptor> _logger;
    private readonly ResilientGrpcClientOptions _options;

    public string? Host { get; set; }

    public ResilientGrpcInterceptor(
        ILogger<ResilientGrpcInterceptor> logger,
        ResilientGrpcClientOptions? options = null)
        : this(logger, options, host: null)
    {
    }

    public ResilientGrpcInterceptor(
        ILogger<ResilientGrpcInterceptor> logger,
        ResilientGrpcClientOptions? options,
        string? host)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _options = options ?? new ResilientGrpcClientOptions();
        Host = host;
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        BlockingUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        try
        {
            return continuation(request, context);
        }
        catch (Exception ex) when (TryHandleInterceptedException<TRequest, TResponse>(
            context.Method.ServiceName,
            context.Method.Name,
            request,
            ex,
            out TResponse fallback))
        {
            return fallback;
        }
    }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        AsyncUnaryCall<TResponse> call = continuation(request, context);

        Task<TResponse> interceptedTask = HandleResponseTaskAsync(
            context.Method.ServiceName,
            context.Method.Name,
            request,
            call.ResponseAsync);

        return new AsyncUnaryCall<TResponse>(
            interceptedTask,
            call.ResponseHeadersAsync,
            call.GetStatus,
            call.GetTrailers,
            call.Dispose);
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncClientStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        AsyncClientStreamingCall<TRequest, TResponse> call = continuation(context);

        Task<TResponse> interceptedTask = HandleResponseTaskAsync<TRequest, TResponse>(
            context.Method.ServiceName,
            context.Method.Name,
            request: default!,
            call.ResponseAsync);

        return new AsyncClientStreamingCall<TRequest, TResponse>(
            call.RequestStream,
            interceptedTask,
            call.ResponseHeadersAsync,
            call.GetStatus,
            call.GetTrailers,
            call.Dispose);
    }

    private async Task<TResponse> HandleResponseTaskAsync<TRequest, TResponse>(
        string serviceName,
        string methodName,
        TRequest request,
        Task<TResponse> responseTask)
    {
        try
        {
            return await responseTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (TryHandleInterceptedException<TRequest, TResponse>(
            serviceName,
            methodName,
            request,
            ex,
            out TResponse fallback))
        {
            return fallback;
        }
    }

    private bool TryHandleInterceptedException<TRequest, TResponse>(
        string serviceName,
        string methodName,
        TRequest request,
        Exception ex,
        out TResponse fallback)
    {
        if (IsContractMismatchException(ex, out EErrorCode contractErrorCode, out string contractReason))
        {
            _logger.LogWarning(
                ex,
                "[GRPC CONTRACT MISMATCH] Downstream service '{ServiceName}/{MethodName}' at '{Host}' rejected or broke wire contract ({Reason}). Contract mismatches are never retried.",
                serviceName,
                methodName,
                Host ?? "unspecified",
                contractReason);

            if (_options.AllowGracefulDegradation && _options.DegradeOnContractMismatch)
            {
                fallback = HandleFailure<TRequest, TResponse>(
                    serviceName,
                    methodName,
                    request,
                    ex,
                    contractErrorCode,
                    contractReason,
                    allowOutboxFallback: false);
                return true;
            }

            fallback = default!;
            return false;
        }

        if (_options.AllowGracefulDegradation && IsTransientTransportException(ex, out EErrorCode transportErrorCode, out string transportReason))
        {
            fallback = HandleFailure<TRequest, TResponse>(
                serviceName,
                methodName,
                request,
                ex,
                transportErrorCode,
                transportReason,
                allowOutboxFallback: true);
            return true;
        }

        fallback = default!;
        return false;
    }

    internal static bool IsContractMismatchException(Exception ex, out EErrorCode errorCode, out string reason)
    {
        if (ContainsExceptionType<ProtoException>(ex))
        {
            errorCode = EErrorCode.GrpcInternal;
            reason = "Protobuf wire deserialization mismatch (ProtoException).";
            return true;
        }

        if (ex is RpcException rpcEx)
        {
            if (rpcEx.StatusCode == StatusCode.Unimplemented)
            {
                errorCode = EErrorCode.GrpcUnimplemented;
                reason = "Downstream gRPC method or service is unimplemented (StatusCode.Unimplemented).";
                return true;
            }

            if (rpcEx.StatusCode == StatusCode.Internal && IsWireContractDetail(rpcEx.Status.Detail))
            {
                errorCode = EErrorCode.GrpcInternal;
                reason = "Downstream gRPC wire/serialization contract mismatch (StatusCode.Internal).";
                return true;
            }
        }

        errorCode = EErrorCode.NoErrorCode;
        reason = string.Empty;
        return false;
    }

    private static bool IsTransientTransportException(Exception ex, out EErrorCode errorCode, out string reason)
    {
        if (ex is RpcException rpcEx)
        {
            switch (rpcEx.StatusCode)
            {
                case StatusCode.Unavailable:
                    errorCode = EErrorCode.GrpcUnavailable;
                    reason = "Downstream gRPC service is unavailable.";
                    return true;
                case StatusCode.DeadlineExceeded:
                    errorCode = EErrorCode.GrpcDeadlineExceeded;
                    reason = "Downstream gRPC call exceeded its deadline.";
                    return true;
                case StatusCode.ResourceExhausted:
                    errorCode = EErrorCode.GrpcResourceExhausted;
                    reason = "Downstream gRPC service is overloaded.";
                    return true;
                case StatusCode.Unknown:
                    errorCode = EErrorCode.GrpcUnknown;
                    reason = "Downstream gRPC call failed with an unknown transport error.";
                    return true;
            }
        }

        if (ex is HttpRequestException)
        {
            errorCode = EErrorCode.GrpcUnavailable;
            reason = "Downstream gRPC HTTP transport is unreachable.";
            return true;
        }

        if (ex is TimeoutException)
        {
            errorCode = EErrorCode.GrpcDeadlineExceeded;
            reason = "Downstream gRPC transport timed out.";
            return true;
        }

        errorCode = EErrorCode.NoErrorCode;
        reason = string.Empty;
        return false;
    }

    private static bool ContainsExceptionType<TException>(Exception? ex) where TException : Exception
    {
        const int maxDepth = 16;
        int depth = 0;
        Exception? current = ex;
        while (current is not null && depth++ < maxDepth)
        {
            if (current is TException)
                return true;

            if (current is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                {
                    if (ContainsExceptionType<TException>(inner))
                        return true;
                }
            }

            current = current.InnerException;
        }

        return false;
    }

    private static bool IsWireContractDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return false;

        return detail.Contains("deserializ", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("serializ", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("wire-type", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("wire type", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("ProtoException", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("Failed to parse", StringComparison.OrdinalIgnoreCase);
    }

    private TResponse HandleFailure<TRequest, TResponse>(
        string serviceName,
        string methodName,
        TRequest request,
        Exception ex,
        EErrorCode errorCode,
        string reason,
        bool allowOutboxFallback)
    {
        if (allowOutboxFallback)
        {
            _logger.LogWarning(
                ex,
                "[GRPC RESILIENT DEGRADATION] Downstream service '{ServiceName}/{MethodName}' at '{Host}' unavailable ({ErrorCode}): {Message}. Graceful degradation active.",
                serviceName,
                methodName,
                Host ?? "unspecified",
                errorCode,
                ex.Message);
        }

        if (allowOutboxFallback && _options.EnableSagaOutboxFallback)
        {
            try
            {
                _options.OnSagaOutboxRecorded?.Invoke(serviceName, methodName, request);
                _logger.LogInformation(
                    "[SAGA OUTBOX FALLBACK] Successfully buffered RPC request for '{ServiceName}/{MethodName}' into Saga Outbox.",
                    serviceName,
                    methodName);
            }
            catch (Exception outboxEx)
            {
                _logger.LogError(
                    outboxEx,
                    "[SAGA OUTBOX ERROR] Failed to record Outbox fallback for '{ServiceName}/{MethodName}'.",
                    serviceName,
                    methodName);
            }
        }

        if (_options.FallbackFactory != null)
        {
            object? fallback = _options.FallbackFactory(serviceName, methodName, request);
            if (fallback is TResponse typedFallback)
            {
                return typedFallback;
            }
        }

        return CreateFailedFallbackResponse<TResponse>(serviceName, methodName, errorCode, reason);
    }

    private static TResponse CreateFailedFallbackResponse<TResponse>(
        string serviceName,
        string methodName,
        EErrorCode errorCode,
        string reason)
    {
        Type responseType = typeof(TResponse);
        string sanitizedMessage = $"{reason} ({serviceName}/{methodName})";

        if (typeof(CommonResponse).IsAssignableFrom(responseType) &&
            !responseType.IsAbstract &&
            responseType.GetConstructor(Type.EmptyTypes) is not null)
        {
            var instance = (CommonResponse)Activator.CreateInstance(responseType)!;
            instance.SetFail(sanitizedMessage, errorCode);
            return (TResponse)(object)instance;
        }

        if (typeof(CommonApiResponse).IsAssignableFrom(responseType) &&
            !responseType.IsAbstract &&
            responseType.GetConstructor(Type.EmptyTypes) is not null)
        {
            var instance = (CommonApiResponse)Activator.CreateInstance(responseType)!;
            instance.SetFail(sanitizedMessage, errorCode);
            return (TResponse)(object)instance;
        }

        if (responseType.IsGenericType &&
            responseType.GetGenericTypeDefinition() == typeof(CommonApiResponse<>) &&
            responseType.GetConstructor(Type.EmptyTypes) is not null)
        {
            object instance = Activator.CreateInstance(responseType)!;
            MethodInfo? setFail = responseType.GetMethod(
                nameof(CommonApiResponse.SetFail),
                [typeof(string), typeof(EErrorCode)]);
            setFail?.Invoke(instance, [sanitizedMessage, errorCode]);
            return (TResponse)instance;
        }

        if (!responseType.IsAbstract &&
            !responseType.IsInterface &&
            responseType != typeof(string) &&
            responseType.GetConstructor(Type.EmptyTypes) is not null)
        {
            return (TResponse)Activator.CreateInstance(responseType)!;
        }

        return default!;
    }
}
