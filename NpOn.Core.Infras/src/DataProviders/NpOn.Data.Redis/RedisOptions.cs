using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.Redis;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for Redis / Dragonfly UDAL services.
/// </summary>
public sealed record RedisOptions : IValidatableObject
{
    public const string SectionName = "Databases:Redis";

    public bool Enabled { get; set; } = true;

    public string? ConnectionString { get; set; }

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Databases:Redis:ConnectionString is required when Redis is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
