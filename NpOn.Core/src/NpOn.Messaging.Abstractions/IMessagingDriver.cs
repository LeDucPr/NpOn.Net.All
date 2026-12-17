namespace Common.Extensions.NpOn.Messaging;

/// <summary>
/// Pure CLR transport driver contract for messaging brokers (MQTT, NATS, ZeroMQ).
/// </summary>
public interface IMessagingDriver : IDisposable, IAsyncDisposable
{
    string Name { get; }
    string Version { get; }
    bool IsConnected { get; }
    IMessagingConnectOptions Options { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<IMessagingResult> ExecuteAsync(IMessagingCommand command, CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure CLR pooled driver factory contract for messaging brokers.
/// </summary>
public interface IMessagingDriverFactory : IAsyncDisposable
{
    int PoolCount { get; }
    ValueTask<IMessagingDriver> GetDriverAsync(CancellationToken cancellationToken = default);
    void ReleaseDriver(IMessagingDriver driver);
}
