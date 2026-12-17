using System.ComponentModel.DataAnnotations;

namespace NpOn.Observability.Tracker;

/// <summary>
/// Severity partition bucket matching TrackerService ClickHouse severity_bucket codes.
/// </summary>
public enum ETrackerPipelineSeverity
{
    [Display(Name = "Normal")]
    Normal = 1,

    [Display(Name = "Warning")]
    Warning = 2,

    [Display(Name = "Error")]
    Error = 3
}

/// <summary>
/// Telemetry category matching TrackerService category codes.
/// </summary>
public enum ETrackerPipelineCategory
{
    [Display(Name = "Gateway HTTP Request")]
    GatewayHttpRequest = 1,

    [Display(Name = "gRPC Inbound")]
    GrpcInbound = 2,

    [Display(Name = "gRPC Outbound")]
    GrpcOutbound = 3,

    [Display(Name = "Database Query")]
    DbQuery = 4,

    [Display(Name = "Database Command")]
    DbCommand = 5,

    [Display(Name = "Domain Event")]
    DomainEvent = 6,

    [Display(Name = "Security Audit")]
    SecurityAudit = 7,

    [Display(Name = "Background Job")]
    BackgroundJob = 8
}

/// <summary>
/// Log level flags matching TrackerService level codes.
/// </summary>
[Flags]
public enum ETrackerPipelineLogLevel : byte
{
    [Display(Name = "Information")]
    Information = 1 << 0,

    [Display(Name = "Warning")]
    Warning = 1 << 1,

    [Display(Name = "Error")]
    Error = 1 << 2,

    [Display(Name = "Critical")]
    Critical = 1 << 3,

    [Display(Name = "Debug")]
    Debug = 1 << 4
}

/// <summary>
/// Log type classification flags matching TrackerService tracker_log_types codes.
/// </summary>
[Flags]
public enum ETrackerPipelineLogType : byte
{
    [Display(Name = "ErrorLog")]
    ErrorLog = 1 << 0,

    [Display(Name = "EventLog")]
    EventLog = 1 << 1,

    [Display(Name = "AuditLog")]
    AuditLog = 1 << 2,

    [Display(Name = "TraceLog")]
    TraceLog = 1 << 3
}

/// <summary>
/// Centralized constants for the tracker telemetry pipeline.
/// </summary>
public static class TrackerPipelineConstants
{
    public const int ErrorChannelCapacity = 10_000;
    public const int WarningChannelCapacity = 10_000;
    public const int NormalChannelCapacity = 20_000;

    public const int ErrorBatchSize = 100;
    public const int ErrorFlushIntervalMs = 500;
    public const int WarningBatchSize = 250;
    public const int WarningFlushIntervalMs = 1_000;
    public const int NormalBatchSize = 500;
    public const int NormalFlushIntervalMs = 2_000;

    public const int PushRpcTimeoutSeconds = 10;
    public const int ShutdownDrainTimeoutSeconds = 3;
    public const int CircuitBreakerFailureThreshold = 3;
    public const int CircuitBreakerOpenSeconds = 30;
    public const int WalReplayIntervalSeconds = 5;

    public const int MaxCaptureBodyChars = 8_192;
    public const int MaxCaptureBodyBytes = 32_768;
    public const int MaxInputPayloadLength = 4_096;
    public const int MaxOutputSummaryLength = 2_048;
    public const int MaxErrorMessageLength = 4_096;
    public const int MaxMessageLength = 2_048;
    public const int MaxAttributeValueLength = 1_024;

    public const int HttpSwitchingProtocolsStatusCode = 101;
    public const int HttpClientErrorMinStatusCode = 400;
    public const int HttpServerErrorMinStatusCode = 500;
    public const double DefaultSlowRequestWarningThresholdMs = 2_000.0;
    public const double DefaultSlowGrpcWarningThresholdMs = 1_000.0;

    public const string MaskedValue = "[REDACTED]";
    public const string TruncatedSuffix = "...[truncated]";
    public const string DefaultServiceName = "Gateway";
    public const string DefaultCorrelationPrefix = "NP";
    public const string LocalhostIpv4 = "127.0.0.1";
    public const string LoopbackIpv6 = "::1";

    public const string TraceparentHeader = "traceparent";
    public const string TraceIdHeader = "X-Trace-Id";
    public const string CorrelationIdHeader = "X-Correlation-Id";
    public const string RequestIdHeader = "X-Request-Id";
    public const string AccountIdHeader = "X-Account-Id";
    public const string ProcessUidHeader = "X-Process-Uid";

    public const string JwtSidClaim = "sid";
    public const string JwtSubClaim = "sub";

    public const string TrackerLogServiceMarker = "TrackerLogService";
}

/// <summary>
/// Immutable in-memory telemetry record produced on hot paths and shipped in background batches via <see cref="ITrackerLogBatchShipper"/>.
/// </summary>
public sealed record TrackerTelemetryRecord
{
    public TrackerTelemetryRecord()
    {
    }

    public long EventDateUnixMs { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public ETrackerPipelineLogLevel Level { get; init; } = ETrackerPipelineLogLevel.Information;
    public string Source { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public ETrackerPipelineLogType[] TrackerLogTypes { get; init; } = [ETrackerPipelineLogType.TraceLog];
    public Dictionary<string, string>? Attributes { get; init; }

    public string TraceId { get; init; } = string.Empty;
    public string CorrelationId { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public string ActionName { get; init; } = string.Empty;
    public ETrackerPipelineCategory Category { get; init; } = ETrackerPipelineCategory.GatewayHttpRequest;
    public ETrackerPipelineSeverity SeverityBucket { get; init; } = ETrackerPipelineSeverity.Normal;
    public bool IsSuccess { get; init; } = true;
    public bool HasWarning { get; init; }
    public int StatusCode { get; init; }
    public double DurationMs { get; init; }
    public string QueryCode { get; init; } = string.Empty;
    public string ErrorCode { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string InputPayload { get; init; } = string.Empty;
    public string OutputSummary { get; init; } = string.Empty;
    public string ClientIp { get; init; } = string.Empty;
    public string AccountId { get; init; } = string.Empty;
    public string ProcessUid { get; init; } = string.Empty;
    public string SpanId { get; init; } = string.Empty;
    public string ParentSpanId { get; init; } = string.Empty;
    public string TargetService { get; init; } = string.Empty;
    public string TargetEndpoint { get; init; } = string.Empty;
}

/// <summary>
/// Non-blocking fire-and-forget telemetry publisher contract.
/// </summary>
public interface ITrackerLogPublisher
{
    bool TryPublish(TrackerTelemetryRecord record);
    long GetDroppedCount(ETrackerPipelineSeverity severity);
}

/// <summary>
/// Outbound transport port used by <see cref="TrackerLogBackgroundFlusher"/> to ship telemetry batches.
/// </summary>
public interface ITrackerLogBatchShipper
{
    Task<bool> ShipBatchAsync(
        IReadOnlyList<TrackerTelemetryRecord> batch,
        CancellationToken cancellationToken = default);
}
