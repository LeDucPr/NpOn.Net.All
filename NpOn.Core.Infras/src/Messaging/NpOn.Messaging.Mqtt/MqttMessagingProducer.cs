using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.MqttExtCm.Commands;
using Common.Infrastructures.NpOn.MqttExtCm.Connections;
using Microsoft.Extensions.Options;

namespace Common.Infrastructures.NpOn.MqttExtCm;

/// <summary>
/// Pure CLR <see cref="IMessagingProducer"/> backed by <see cref="MqttDriver"/>.
/// </summary>
public sealed class MqttMessagingProducer : IMessagingProducer
{
    private readonly MqttDriver _driver;
    private readonly EMqttQosLevel _defaultQos;

    public MqttMessagingProducer(MqttDriver driver, IOptions<MqttOptions>? options = null)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _defaultQos = options?.Value.DefaultQos ?? EMqttQosLevel.AtLeastOnce;
    }

    public string ProviderName => "Mqtt";

    public async Task PublishAsync(MessagingEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (!_driver.IsConnected)
        {
            await _driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }

        var userProps = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["message_id"] = envelope.MessageId.ToString("N")
        };

        if (!string.IsNullOrWhiteSpace(envelope.TraceParent))
        {
            userProps["traceparent"] = envelope.TraceParent;
        }

        if (!string.IsNullOrWhiteSpace(envelope.CorrelationId))
        {
            userProps["correlation_id"] = envelope.CorrelationId;
        }

        var command = MqttMessageCommand.CreatePublish(
            envelope.Topic,
            envelope.Payload.ToArray(),
            _defaultQos,
            retain: false,
            userProperties: userProps);

        IMessagingResult result = await _driver.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
        if (!result.Status)
        {
            throw new InvalidOperationException(
                result.ErrorMessage ?? "MQTT publish failed.",
                result.LastException);
        }
    }
}
