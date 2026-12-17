using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.Sqlite;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for SQLite UDAL services.
/// </summary>
public sealed record SqliteOptions : IValidatableObject
{
    public const string SectionName = "Databases:Sqlite";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; } = "Data Source=:memory:";

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Databases:Sqlite:ConnectionString is required when SQLite is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
