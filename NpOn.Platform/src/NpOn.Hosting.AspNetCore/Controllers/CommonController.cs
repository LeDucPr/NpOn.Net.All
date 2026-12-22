using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Common.Extensions.NpOn.CommonEnums;
using Grpc.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Security.Jwt.Services;
using ProtoBuf;

namespace NpOn.Hosting.AspNetCore.Controllers;

/// <summary>
/// Base MVC controller providing unified exception handling, trace-ID header propagation, and scoped logging.
/// Hosted in <c>NpOn.Hosting.AspNetCore</c> (preserving <c>NpOn.Security.Jwt.Controllers</c> namespace compatibility)
/// so <c>NpOn.Security.Jwt</c> remains completely decoupled from <c>NpOn.Grpc</c>.
/// </summary>
public class CommonController(
    ILogger<CommonController> logger,
    ContextService contextService) : ControllerBase
{
    public const string UpstreamGrpcStatusHeaderName = "X-Upstream-Grpc-Status";
    protected Task<CommonApiResponse<T>> ProcessRequest<T>(Func<CommonApiResponse<T>, Task> processFunc) =>
        ProcessRequest(null, processFunc);

    protected async Task<CommonApiResponse<T>> ProcessRequest<T>(
        object? request,
        Func<CommonApiResponse<T>, Task> processFunc)
    {
        _ = request;
        string traceId = ResolveActiveTraceId();
        var response = new CommonApiResponse<T> { TraceId = traceId };

        try
        {
            await processFunc(response).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HandlerException(ex, response);
        }

        if (string.IsNullOrWhiteSpace(response.TraceId))
            response.TraceId = traceId;
        ApplyTraceResponseHeaders(response.TraceId);

        return response;
    }

    protected async Task<CommonApiResponse> ProcessRequest(Func<CommonApiResponse, Task> processFunc)
    {
        string traceId = ResolveActiveTraceId();
        var response = new CommonApiResponse { TraceId = traceId };

        try
        {
            await processFunc(response).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            HandlerException(ex, response);
        }

        if (string.IsNullOrWhiteSpace(response.TraceId))
            response.TraceId = traceId;
        ApplyTraceResponseHeaders(response.TraceId);

        return response;
    }

    private string ResolveActiveTraceId()
    {
        string ambient = AmbientTraceContext.CurrentTraceId;
        if (!string.IsNullOrWhiteSpace(ambient))
            return ambient;

        Activity? activity = Activity.Current;
        if (activity != null && activity.TraceId != default)
            return activity.TraceId.ToString();

        return HttpContext?.TraceIdentifier ?? string.Empty;
    }

    private void ApplyTraceResponseHeaders(string? traceId)
    {
        var headers = HttpContext?.Response?.Headers;
        if (headers == null)
            return;

        if (!string.IsNullOrWhiteSpace(traceId) && !headers.ContainsKey("X-Trace-Id"))
            headers["X-Trace-Id"] = traceId;

        string correlationId = AmbientTraceContext.CurrentCorrelationId;
        if (!string.IsNullOrWhiteSpace(correlationId) && !headers.ContainsKey("X-Correlation-Id"))
            headers["X-Correlation-Id"] = correlationId;
    }

    private bool IsDevelopmentEnvironment() =>
        HttpContext?.RequestServices?.GetService<IHostEnvironment>()?.IsDevelopment() == true;

    protected void HandlerException<T>(Exception e, CommonApiResponse<T> response)
    {
        if (TryMapGrpcException(e, out EErrorCode errorCode, out string? sanitizedMessage, out string upstreamStatus, out bool logAsError))
        {
            ApplyUpstreamGrpcStatusHeader(upstreamStatus);
            if (logAsError)
                LogError(e);
            else
                LogWarning($"Upstream gRPC call failed ({upstreamStatus}): {errorCode}");

            if (string.IsNullOrEmpty(sanitizedMessage))
                response.SetFail(errorCode);
            else
                response.SetFail(sanitizedMessage, errorCode);
            return;
        }

        LogError(e);
        if (IsDevelopmentEnvironment())
            ExceptionDispatchInfo.Capture(e).Throw();

        response.SetFail(EErrorCode.InternalExceptions);
    }

    protected void HandlerException(Exception e, CommonApiResponse response)
    {
        if (TryMapGrpcException(e, out EErrorCode errorCode, out string? sanitizedMessage, out string upstreamStatus, out bool logAsError))
        {
            ApplyUpstreamGrpcStatusHeader(upstreamStatus);
            if (logAsError)
                LogError(e);
            else
                LogWarning($"Upstream gRPC call failed ({upstreamStatus}): {errorCode}");

            if (string.IsNullOrEmpty(sanitizedMessage))
                response.SetFail(errorCode);
            else
                response.SetFail(sanitizedMessage, errorCode);
            return;
        }

        LogError(e);
        if (IsDevelopmentEnvironment())
            ExceptionDispatchInfo.Capture(e).Throw();

        response.SetFail(EErrorCode.InternalExceptions);
    }

    private void ApplyUpstreamGrpcStatusHeader(string upstreamStatus)
    {
        var httpResponse = HttpContext?.Response;
        if (httpResponse is null || httpResponse.HasStarted || string.IsNullOrWhiteSpace(upstreamStatus))
            return;

        httpResponse.Headers[UpstreamGrpcStatusHeaderName] = upstreamStatus;
    }

    private static bool TryMapGrpcException(
        Exception ex,
        out EErrorCode errorCode,
        out string? sanitizedMessage,
        out string upstreamStatus,
        out bool logAsError)
    {
        if (ex is RpcException rpcEx)
        {
            upstreamStatus = rpcEx.StatusCode.ToString();
            switch (rpcEx.StatusCode)
            {
                case global::Grpc.Core.StatusCode.Unauthenticated:
                    errorCode = EErrorCode.Unauthorized;
                    sanitizedMessage = null;
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.Unavailable:
                    errorCode = EErrorCode.GrpcUnavailable;
                    sanitizedMessage = "Upstream gRPC service is temporarily unavailable.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.DeadlineExceeded:
                    errorCode = EErrorCode.GrpcDeadlineExceeded;
                    sanitizedMessage = "Upstream gRPC request timed out.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.Unimplemented:
                    errorCode = EErrorCode.GrpcUnimplemented;
                    sanitizedMessage = "Upstream gRPC operation is not implemented or contract version mismatched.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.PermissionDenied:
                    errorCode = EErrorCode.GrpcPermissionDenied;
                    sanitizedMessage = "Permission denied by upstream gRPC service.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.InvalidArgument:
                    errorCode = EErrorCode.NullRequestExceptions;
                    sanitizedMessage = "Invalid request argument rejected by upstream gRPC service.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.NotFound:
                    errorCode = EErrorCode.GrpcNotFound;
                    sanitizedMessage = "Requested resource was not found in upstream gRPC service.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.ResourceExhausted:
                    errorCode = EErrorCode.GrpcResourceExhausted;
                    sanitizedMessage = "Upstream gRPC service is overloaded.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.Cancelled:
                    errorCode = EErrorCode.GrpcCancelled;
                    sanitizedMessage = "Upstream gRPC request was cancelled.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.AlreadyExists:
                    errorCode = EErrorCode.GrpcAlreadyExists;
                    sanitizedMessage = "Resource already exists in upstream gRPC service.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.FailedPrecondition:
                    errorCode = EErrorCode.GrpcFailedPrecondition;
                    sanitizedMessage = "Upstream gRPC precondition failed.";
                    logAsError = false;
                    return true;
                case global::Grpc.Core.StatusCode.Internal:
                    errorCode = EErrorCode.GrpcInternal;
                    sanitizedMessage = "Upstream gRPC internal or contract serialization error.";
                    logAsError = true;
                    return true;
                default:
                    errorCode = EErrorCode.GrpcUnknown;
                    sanitizedMessage = "Upstream gRPC communication error.";
                    logAsError = true;
                    return true;
            }
        }

        if (ex is ProtoException)
        {
            errorCode = EErrorCode.GrpcInternal;
            sanitizedMessage = "Upstream gRPC contract serialization mismatch.";
            upstreamStatus = "ContractMismatch";
            logAsError = true;
            return true;
        }

        errorCode = EErrorCode.NoErrorCode;
        sanitizedMessage = null;
        upstreamStatus = string.Empty;
        logAsError = true;
        return false;
    }

    #region Log

    protected void LogError(Exception exception, string message)
    {
        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogError(exception, "CommonController Exception {Message}", message);
        }
    }

    protected void LogError(Exception exception, string message, params object?[] args)
    {
        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogError(exception, "CommonController Exception {Message}", [..(object[])[message], ..args]);
        }
    }

    protected void LogError(Exception exception, params object?[] args)
    {
        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogError(exception, "CommonController Exception {Message}", args);
        }
    }

    protected void LogError(Exception exception)
    {
        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogError(exception, "CommonController Exception {Message}", exception.Message);
        }
    }

    protected void LogError(IEnumerable<string>? message)
    {
        if (message == null)
            return;

        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogError("CommonController Error {Message}", message);
        }
    }

    protected void LogError(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogError("CommonController Error {Message}", message);
        }
    }

    protected void LogWarning(string message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogWarning("CommonController Warning {Message}", message);
        }
    }

    protected void LogWarning(string message, params object?[] args)
    {
        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogWarning("CommonController Warning {Message}", [..(object[])[message], ..args]);
        }
    }

    protected void LogInformation(string message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        using (logger.BeginScope(new Dictionary<string, object> { ["RefererUrl"] = contextService.RefererUrl() }))
        {
            logger.LogInformation("CommonController Information {Message}", message);
        }
    }

    #endregion Log
}
