using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.ElasticSearch;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for ElasticSearch UDAL services.
/// </summary>
public sealed record ElasticSearchOptions : IValidatableObject
{
    public const string SectionName = "Databases:ElasticSearch";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; }

    public string? ConnectionStrings
    {
        get => ConnectionString;
        set => ConnectionString = value;
    }

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Databases:ElasticSearch:ConnectionStrings is required when ElasticSearch is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
