using Common.Extensions.NpOn.CommonMode;

namespace Common.Extensions.NpOn.Messaging;

public sealed record MessagingEnvelope
{
    public MessagingEnvelope()
    {
    }

    public Guid MessageId { get; set; } = IndexerMode.CreateGuidV7();
    public string Topic { get; set; } = string.Empty;
    public string? Key { get; set; }
    public ReadOnlyMemory<byte> Payload { get; set; }
    public string? TraceParent { get; set; }
    public string? CorrelationId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public interface IMessagingProducer
{
    string ProviderName { get; }
    Task PublishAsync(MessagingEnvelope envelope, CancellationToken cancellationToken = default);
}

public interface IMessagingConsumer
{
    string ProviderName { get; }
    Task StartConsumingAsync(
        string topic,
        Func<MessagingEnvelope, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default);
}
