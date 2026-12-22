using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.KafkaExtCm.Receivers;

/// <summary>
/// Marker interface for Kafka consumers.
/// </summary>
public interface IKafkaConsumer
{
}

/// <summary>
/// Typed Kafka consumer contract for messages of type <typeparamref name="T"/>.
/// </summary>
public interface IKafkaConsumer<T> : IKafkaConsumer where T : CommonMessageContent
{
    void AddHandler();
}
