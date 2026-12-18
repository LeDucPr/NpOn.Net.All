using System.Text;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.KafkaExtCm.Senders;
using Common.Infrastructures.NpOn.KafkaExtCm.Topics;
using Confluent.Kafka;

namespace Common.Infrastructures.NpOn.KafkaExtCm;

/// <summary>
/// Pure CLR <see cref="IMessagingProducer"/> backed by Confluent.Kafka <see cref="IProducer{TKey,TValue}"/>.
/// </summary>
public sealed class KafkaMessagingProducer : IMessagingProducer, IDisposable
{
    private readonly IKafkaTopic _kafkaTopic;
    private readonly Lazy<IProducer<string, byte[]>> _producer;
    private int _disposed;

    public KafkaMessagingProducer(IKafkaTopic kafkaTopic)
    {
        _kafkaTopic = kafkaTopic ?? throw new ArgumentNullException(nameof(kafkaTopic));
        _producer = new Lazy<IProducer<string, byte[]>>(() =>
        {
            ProducerConfig cfg = KafkaProducer.CreateOptimizedProducerConfig(_kafkaTopic.GetKafkaConfig());
            return new ProducerBuilder<string, byte[]>(cfg).Build();
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string ProviderName => "Kafka";

    public async Task PublishAsync(MessagingEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        string topic = string.IsNullOrWhiteSpace(envelope.Topic)
            ? _kafkaTopic.GetTopicName()
            : envelope.Topic;

        var headers = new Headers
        {
            { "message_id", Encoding.UTF8.GetBytes(envelope.MessageId.ToString("N")) }
        };

        if (!string.IsNullOrWhiteSpace(envelope.TraceParent))
        {
            headers.Add("traceparent", Encoding.UTF8.GetBytes(envelope.TraceParent));
        }

        if (!string.IsNullOrWhiteSpace(envelope.CorrelationId))
        {
            headers.Add("correlation_id", Encoding.UTF8.GetBytes(envelope.CorrelationId));
        }

        var message = new Message<string, byte[]>
        {
            Key = envelope.Key ?? envelope.MessageId.ToString("N"),
            Value = envelope.Payload.ToArray(),
            Headers = headers
        };

        await _producer.Value.ProduceAsync(topic, message, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_producer.IsValueCreated)
        {
            try
            {
                _producer.Value.Flush(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Ignore flush errors during dispose.
            }
            _producer.Value.Dispose();
        }
    }
}
