using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.Mssql;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for SQL Server (MSSQL) UDAL services.
/// </summary>
public sealed record MssqlOptions : IValidatableObject
{
    public const string SectionName = "Databases:Mssql";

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
                "Databases:Mssql:ConnectionString is required when MSSQL is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
