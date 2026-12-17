using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.Postgres;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for PostgreSQL UDAL services.
/// </summary>
public sealed record PostgresOptions : IValidatableObject
{
    public const string SectionName = "Databases:Postgres";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; }

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public string? ReadReplicaConnectionStrings { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Databases:Postgres:ConnectionString is required when Postgres is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
