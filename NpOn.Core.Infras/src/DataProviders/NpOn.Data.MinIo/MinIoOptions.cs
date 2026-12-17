using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Infrastructures.NpOn.MinIoExtCm.Connections;

namespace NpOn.Data.MinIo;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for MinIO object storage UDAL services.
/// </summary>
public sealed record MinIoOptions : IValidatableObject
{
    public const string SectionName = "Databases:MinIo";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; }

    public string? Endpoint { get; set; }

    public string? AccessKey { get; set; }

    public string? SecretKey { get; set; }

    public string Region { get; set; } = "us-east-1";

    public bool UseSsl { get; set; } = true;

    public string? DefaultBucket { get; set; }

    public MinIoObjectLockConfig? ObjectLock { get; set; }

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled &&
            string.IsNullOrWhiteSpace(ConnectionString) &&
            string.IsNullOrWhiteSpace(Endpoint))
        {
            yield return new ValidationResult(
                "Databases:MinIo:ConnectionString or Endpoint is required when MinIO is enabled.",
                [nameof(ConnectionString), nameof(Endpoint)]);
        }
    }
}
