using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Commands;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Connections;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Results;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.TwoWay;

public class ZeroMqTwoWayProvider : IZeroMqTwoWayProvider
{
    public int HandlerCount { get; private set; }
    public IMessagingDriverFactory? Factory { get; set; }
    public EDb DbType { get; set; }

    private readonly List<BaseZeroMqTwoWayHandler> _handlers = [];
    private readonly ZeroMqConnectOption _connectOption;
    private bool _isDestroyed;

    public bool BuildFactory(out string? errorString)
    {
        (bool success, errorString) = BuildFactoryAsync().GetAwaiter().GetResult();
        return success;
    }

    public async Task<(bool Success, string? ErrorString)> BuildFactoryAsync(CancellationToken cancellationToken = default)
    {
        if (Factory != null)
        {
            await Factory.DisposeAsync().ConfigureAwait(false);
            Factory = null;
        }

        _isDestroyed = false;

        // Bind only ONE server RouterSocket per endpoint; binding HandlerCount times causes AddressAlreadyInUseException.
        const int serverConnectionCount = 1;
        if (HandlerCount > 0)
        {
            _connectOption.IsServerMode = true;
        }

        Factory = new ZeroMqDriverFactory(_connectOption, serverConnectionCount);

        if (_handlers.Count == 0)
            return (true, null);

        IMessagingDriver? driver = null;
        try
        {
            driver = await Factory.GetDriverAsync(cancellationToken).ConfigureAwait(false);

            foreach (var handler in _handlers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var channel = handler.Channel;
                Func<string, Task<string>> callback = async payload =>
                    await handler.ParseAndTriggerAsync(payload).ConfigureAwait(false);

                var command = new ZeroMqCommand(channel, callback);
                var result = await driver.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
                if (!result.Status)
                {
                    return (false, $"Failed to register handler for channel {channel}.");
                }
            }

            return (true, null);
        }
        finally
        {
            if (driver != null)
            {
                Factory.ReleaseDriver(driver);
            }
        }
    }

    public ZeroMqTwoWayProvider(IMessagingConnectOptions connectOption)
    {
        DbType = EDb.ZeroMqRunAsDbFlow;
        if (connectOption is not ZeroMqConnectOption zmqConnectOption)
            throw new ArgumentException(
                $"Expected {nameof(ZeroMqConnectOption)} but received {connectOption.GetType().Name}.",
                nameof(connectOption));
        zmqConnectOption.SetSessionTimeout(0);
        _connectOption = zmqConnectOption;
    }

    public static ZeroMqTwoWayProvider? operator +(ZeroMqTwoWayProvider? factory,
        BaseZeroMqTwoWayHandler? handler)
    {
        if (factory == null || handler == null)
            return factory;

        if (factory._isDestroyed)
            throw new ObjectDisposedException(nameof(ZeroMqTwoWayProvider),
                "Cannot add handlers after DestroyInternal has been called.");

        factory._handlers.Add(handler);
        factory.HandlerCount++;
        return factory;
    }

    public void DestroyInternal()
    {
        DestroyInternalAsync().GetAwaiter().GetResult();
    }

    public async Task DestroyInternalAsync()
    {
        if (_isDestroyed) return;
        _isDestroyed = true;

        if (Factory != null)
        {
            await Factory.DisposeAsync().ConfigureAwait(false);
            Factory = null;
        }

        _handlers.Clear();
        HandlerCount = 0;
    }

    public Task<IMessagingResult?> SendAsync<TRequest>(TRequest request)
    {
        if (request is ZeroMqMessage zMsg && !string.IsNullOrWhiteSpace(zMsg.Channel))
        {
            return SendRawAsync(zMsg.Channel, zMsg.Payload ?? string.Empty);
        }

        string resolvedChannel = _handlers.Count == 1
            ? _handlers[0].Channel
            : typeof(TRequest).Name;

        return SendAsync(resolvedChannel, request);
    }

    public Task<IMessagingResult?> SendAsync<TRequest>(string channel, TRequest request)
    {
        if (string.IsNullOrWhiteSpace(channel))
            throw new ArgumentException("Target ZeroMQ channel must not be empty.", nameof(channel));

        var json = JsonModeWithCache.ToJson(request) ?? string.Empty;
        return SendRawAsync(channel, json);
    }

    private async Task<IMessagingResult?> SendRawAsync(string channel, string payload)
    {
        var command = new ZeroMqCommand(channel, payload);
        if (Factory == null)
            return new ZeroMqResultSetWrapper().SetFail(EDbError.Connection);

        IMessagingDriver? driver = null;
        try
        {
            driver = await Factory.GetDriverAsync().ConfigureAwait(false);
            return await driver.ExecuteAsync(command).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return new ZeroMqResultSetWrapper().SetFail(EDbError.Connection);
        }
        finally
        {
            if (driver != null)
            {
                Factory.ReleaseDriver(driver);
            }
        }
    }

    public void Dispose()
    {
        DestroyInternal();
        GC.SuppressFinalize(this);
    }
}
