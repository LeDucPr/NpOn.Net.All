using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.MongoDb;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for MongoDB UDAL services.
/// </summary>
public sealed record MongoDbOptions : IValidatableObject
{
    public const string SectionName = "Databases:MongoDb";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; }

    public string DatabaseName { get; set; } = "np_on_db";

    public string? CollectionName { get; set; }

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Databases:MongoDb:ConnectionString is required when MongoDB is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
