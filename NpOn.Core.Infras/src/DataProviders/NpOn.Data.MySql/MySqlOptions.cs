using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.MySql;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for MySQL UDAL services.
/// </summary>
public sealed record MySqlOptions : IValidatableObject
{
    public const string SectionName = "Databases:MySql";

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
                "Databases:MySql:ConnectionString is required when MySQL is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
