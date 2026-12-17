using Common.Extensions.NpOn.CommonGrpcContract;

namespace Common.Infrastructures.NpOn.KafkaExtCm.Generics;

/// <summary>
/// Resolves Kafka topic and partition routing metadata from message payload type <typeparamref name="T"/>.
/// </summary>
public class KafkaComponent<T> where T : CommonMessageContent
{
    public KafkaComponent() : this(null)
    {
    }

    public KafkaComponent(string? configuredTopic)
    {
        TypeT = typeof(T);
        string? typeTFullname = TypeT.FullName;
        var parts = typeTFullname?.Split('.');
        IsEnableType = parts is { Length: >= 2 };

        string defaultTopic = IsEnableType ? parts![^2] : (TypeT.Namespace ?? "npon");
        TopicName = string.IsNullOrWhiteSpace(configuredTopic) ? defaultTopic : configuredTopic;
        PartitionName = IsEnableType ? parts![^1] : TypeT.Name;
        RoutingKey = $"{TopicName}.{PartitionName}";
    }

    public Type TypeT { get; init; }
    public string? HashType => TypeT.FullName?.GetHashCode().ToString();
    public bool IsEnableType { get; }
    public string TopicName { get; }
    public string PartitionName { get; }
    public string RoutingKey { get; }
}
