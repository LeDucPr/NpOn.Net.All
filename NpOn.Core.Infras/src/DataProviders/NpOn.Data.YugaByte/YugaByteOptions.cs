using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.YugaByte;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for YugaByteDB (YSQL) UDAL services.
/// </summary>
public sealed record YugaByteOptions : IValidatableObject
{
    public const string SectionName = "Databases:YugaBytePg";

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
                "Databases:YugaBytePg:ConnectionStrings is required when YugaByteDB is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
