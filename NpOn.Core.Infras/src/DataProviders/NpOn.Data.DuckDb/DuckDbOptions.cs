using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.DuckDb;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for DuckDB UDAL services.
/// </summary>
public sealed record DuckDbOptions : IValidatableObject
{
    public const string SectionName = "Databases:DuckDb";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; } = "DataSource=:memory:";

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Databases:DuckDb:ConnectionString is required when DuckDB is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
