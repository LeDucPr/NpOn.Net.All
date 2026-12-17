using System.ComponentModel.DataAnnotations;
using Confluent.Kafka;

namespace Common.Infrastructures.NpOn.KafkaExtCm;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for Apache Kafka / Redpanda messaging.
/// </summary>
public sealed record KafkaOptions : IValidatableObject
{
    public const string SectionName = "Messaging:Kafka";

    public bool Enabled { get; set; } = true;

    public string BootstrapServers { get; set; } = "localhost:9092";

    public string ConnectionString
    {
        get => BootstrapServers;
        set => BootstrapServers = value;
    }

    public string TopicName { get; set; } = "npon.events";

    public string? SaslUsername { get; set; }

    public string? SaslPassword { get; set; }

    public SaslMechanism SaslMechanism { get; set; } = SaslMechanism.ScramSha256;

    [Range(1, 1024)]
    public int Partitions { get; set; } = 1;

    [Range(1, 32)]
    public short ReplicationFactor { get; set; } = 1;

    public bool EnsureTopicOnStartup { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(BootstrapServers))
        {
            yield return new ValidationResult(
                "Messaging:Kafka:BootstrapServers is required when Kafka is enabled.",
                [nameof(BootstrapServers)]);
        }
    }
}
