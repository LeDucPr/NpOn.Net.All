using System.Text;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Commands;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Connections;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm;

/// <summary>
/// Pure CLR <see cref="IMessagingProducer"/> backed by <see cref="ZeroMqDriver"/>.
/// </summary>
public sealed class ZeroMqMessagingProducer : IMessagingProducer
{
    private readonly ZeroMqDriver _driver;

    public ZeroMqMessagingProducer(ZeroMqDriver driver)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
    }

    public string ProviderName => "ZeroMq";

    public async Task PublishAsync(MessagingEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (!_driver.IsConnected)
        {
            await _driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }

        string payloadText = envelope.Payload.IsEmpty
            ? string.Empty
            : Encoding.UTF8.GetString(envelope.Payload.Span);

        var command = new ZeroMqCommand(envelope.Topic, payloadText)
        {
            MessageId = envelope.MessageId.ToString("N")
        };

        IMessagingResult result = await _driver.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!result.Status)
            {
                throw new InvalidOperationException(
                    result.ErrorMessage ?? "ZeroMQ publish failed.",
                    result.LastException);
            }
        }
        finally
        {
            if (result is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
