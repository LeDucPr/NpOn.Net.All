using System.Text;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using RabbitMQ.Client;

namespace Common.Infrastructures.NpOn.RabbitMqExtMs;

/// <summary>
/// Pure CLR <see cref="IMessagingProducer"/> backed by <see cref="IRabbitMqConnection"/>.
/// </summary>
public sealed class RabbitMqMessagingProducer : IMessagingProducer
{
    private readonly IRabbitMqConnection _connection;

    public RabbitMqMessagingProducer(IRabbitMqConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    public string ProviderName => "RabbitMq";

    public async Task PublishAsync(MessagingEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        string exchangeName = _connection.ExchangeName;
        string routingKey = string.IsNullOrWhiteSpace(envelope.Topic) ? "default" : envelope.Topic;

        var headers = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["message_id"] = envelope.MessageId.ToString("N")
        };

        if (!string.IsNullOrWhiteSpace(envelope.TraceParent))
        {
            headers["traceparent"] = Encoding.UTF8.GetBytes(envelope.TraceParent);
        }

        if (!string.IsNullOrWhiteSpace(envelope.CorrelationId))
        {
            headers["correlation_id"] = Encoding.UTF8.GetBytes(envelope.CorrelationId);
        }

        var props = new BasicProperties
        {
            Persistent = true,
            MessageId = envelope.MessageId.ToString("N"),
            Headers = headers
        };

        IChannel? channel = null;
        try
        {
            channel = await _connection.RentPublishChannelAsync(cancellationToken).ConfigureAwait(false);
            await channel.BasicPublishAsync(
                exchange: exchangeName,
                routingKey: routingKey,
                mandatory: false,
                basicProperties: props,
                body: envelope.Payload,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (channel is not null)
            {
                await _connection.ReturnPublishChannelAsync(channel).ConfigureAwait(false);
            }
        }
    }
}
