using System.ComponentModel.DataAnnotations;

namespace NpOn.Observability.Tracker.Options;

/// <summary>
/// Configuration options governing gateway and gRPC telemetry capture, WAL fallback, and circuit breaking.
/// </summary>
public sealed record TrackerPipelineOptions
{
    public const string SectionName = "Observability:Tracker";

    public bool Enabled { get; set; } = true;
    public bool CapturePayload { get; set; } = true;

    [Required]
    public string ServiceName { get; set; } = TrackerPipelineConstants.DefaultServiceName;

    [Required]
    public string CorrelationPrefix { get; set; } = TrackerPipelineConstants.DefaultCorrelationPrefix;

    [Range(1.0, 600_000.0)]
    public double SlowRequestWarningThresholdMs { get; set; } = TrackerPipelineConstants.DefaultSlowRequestWarningThresholdMs;

    [Range(1.0, 600_000.0)]
    public double SlowGrpcWarningThresholdMs { get; set; } = TrackerPipelineConstants.DefaultSlowGrpcWarningThresholdMs;

    public bool EnableWalFallback { get; set; } = true;

    [Required]
    public string WalDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "npon-telemetry-wal");

    [Range(1, 10_000)]
    public int MaxWalFiles { get; set; } = 200;

    [Range(1, 100)]
    public int CircuitBreakerFailureThreshold { get; set; } = TrackerPipelineConstants.CircuitBreakerFailureThreshold;

    [Range(5, 3600)]
    public int CircuitBreakerOpenSeconds { get; set; } = TrackerPipelineConstants.CircuitBreakerOpenSeconds;
}
