using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.Neo4j;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for Neo4j UDAL services.
/// </summary>
public sealed record Neo4jOptions : IValidatableObject
{
    public const string SectionName = "Databases:Neo4j";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; }

    public string DatabaseName { get; set; } = "neo4j";

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Databases:Neo4j:ConnectionString is required when Neo4j is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
