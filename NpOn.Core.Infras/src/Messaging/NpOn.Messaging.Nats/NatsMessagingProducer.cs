using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.NatsExtCm.Commands;
using Common.Infrastructures.NpOn.NatsExtCm.Connections;
using Microsoft.Extensions.Options;

namespace Common.Infrastructures.NpOn.NatsExtCm;

/// <summary>
/// Pure CLR <see cref="IMessagingProducer"/> backed by <see cref="NatsDriver"/>.
/// </summary>
public sealed class NatsMessagingProducer : IMessagingProducer
{
    private readonly NatsDriver _driver;
    private readonly bool _useJetStream;

    public NatsMessagingProducer(NatsDriver driver, IOptions<NatsOptions>? options = null)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _useJetStream = options?.Value.UseJetStream ?? true;
    }

    public string ProviderName => "Nats";

    public async Task PublishAsync(MessagingEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (!_driver.IsConnected)
        {
            await _driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["message_id"] = envelope.MessageId.ToString("N")
        };

        if (!string.IsNullOrWhiteSpace(envelope.TraceParent))
        {
            headers["traceparent"] = envelope.TraceParent;
        }

        if (!string.IsNullOrWhiteSpace(envelope.CorrelationId))
        {
            headers["correlation_id"] = envelope.CorrelationId;
        }

        var command = _useJetStream
            ? NatsJetStreamCommand.CreatePublish(envelope.Topic, envelope.Payload.ToArray(), headers)
            : NatsJetStreamCommand.CreateCorePublish(envelope.Topic, envelope.Payload.ToArray(), headers);

        IMessagingResult result = await _driver.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
        if (!result.Status)
        {
            throw new InvalidOperationException(
                result.ErrorMessage ?? "NATS publish failed.",
                result.LastException);
        }
    }
}
