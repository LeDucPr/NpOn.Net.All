using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;

namespace NpOn.Data.Cassandra;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for Cassandra / ScyllaDB UDAL services.
/// </summary>
public sealed record CassandraOptions : IValidatableObject
{
    public const string SectionName = "Databases:Cassandra";

    public bool Enabled { get; set; } = true;

    public string? Keyspace { get; set; }

    public string? KeySpace
    {
        get => Keyspace;
        set => Keyspace = value;
    }

    public string? ConnectionString { get; set; }

    public string[]? ContactAddresses { get; set; }

    [Range(1, 10_000)]
    public int? ConnectionNumber { get; set; }

    public IObjectPoolStore? PoolStore { get; set; }

    public bool IsUseCaching { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled &&
            string.IsNullOrWhiteSpace(ConnectionString) &&
            ContactAddresses is not { Length: > 0 })
        {
            yield return new ValidationResult(
                "Databases:Cassandra:ConnectionString or ContactAddresses is required when Cassandra is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
