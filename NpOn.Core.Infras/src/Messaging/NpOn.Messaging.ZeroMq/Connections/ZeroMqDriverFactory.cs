using System.Collections.Concurrent;
using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.Connections;

/// <summary>
/// Pure CLR pooled driver factory for NetMQ/ZeroMQ drivers backed by <see cref="SemaphoreSlim"/>.
/// </summary>
public sealed class ZeroMqDriverFactory : IMessagingDriverFactory
{
    private readonly ZeroMqConnectOption _option;
    private readonly int _poolSize;
    private readonly SemaphoreSlim _semaphore;
    private readonly ConcurrentQueue<ZeroMqDriver> _pool = new();
    private readonly ConcurrentBag<ZeroMqDriver> _allDrivers = new();
    private volatile bool _disposed;

    public ZeroMqDriverFactory(IMessagingConnectOptions option, int connectionNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(option);
        _option = option as ZeroMqConnectOption
                  ?? throw new ArgumentException($"Invalid options for ZeroMQ. Expected {nameof(ZeroMqConnectOption)}.", nameof(option));
        _poolSize = Math.Max(1, connectionNumber);
        _semaphore = new SemaphoreSlim(_poolSize, _poolSize);
    }

    public int PoolCount => _poolSize;

    public async ValueTask<IMessagingDriver> GetDriverAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_pool.TryDequeue(out ZeroMqDriver? driver))
            {
                if (!driver.IsConnected)
                {
                    await driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
                }

                return driver;
            }

            var created = new ZeroMqDriver(_option, _option.PoolStore);
            await created.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _allDrivers.Add(created);
            return created;
        }
        catch
        {
            _semaphore.Release();
            throw;
        }
    }

    public void ReleaseDriver(IMessagingDriver driver)
    {
        if (_disposed)
        {
            return;
        }

        if (driver is ZeroMqDriver zmqDriver)
        {
            _pool.Enqueue(zmqDriver);
        }

        _semaphore.Release();
    }

    public async Task ResetAsync()
    {
        while (_pool.TryDequeue(out _))
        {
        }

        foreach (ZeroMqDriver driver in _allDrivers)
        {
            try
            {
                await driver.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup errors on reset.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await ResetAsync().ConfigureAwait(false);
        _semaphore.Dispose();
        GC.SuppressFinalize(this);
    }
}
