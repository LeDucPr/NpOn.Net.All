using System.Diagnostics;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.NatsExtCm.Commands;
using Common.Infrastructures.NpOn.NatsExtCm.Results;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;
using NATS.Client.ObjectStore;
using NATS.Net;

namespace Common.Infrastructures.NpOn.NatsExtCm.Connections;

public class NatsDriver : IMessagingDriver
{
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private NatsClient? _client;
    private readonly NatsConnectOptions _natsOptions;
    private int _disposed;

    public string Name { get; private set; } = "NpOn-V3.NatsDriver";
    public string Version { get; private set; } = "2.0";
    public bool IsConnected => _client is { Connection.ConnectionState: NatsConnectionState.Open };
    public bool IsValidSession => IsConnected;
    public IMessagingConnectOptions Options => _natsOptions;

    public NatsDriver(IMessagingConnectOptions option)
    {
        _natsOptions = option as NatsConnectOptions
                       ?? throw new ArgumentException($"Expected {nameof(NatsConnectOptions)}.", nameof(option));
    }

    public object? GetConnection() => _client;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (IsConnected) return;

        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (IsConnected) return;

            var stale = Interlocked.Exchange(ref _client, null);
            if (stale != null)
            {
                try
                {
                    await stale.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore errors disposing stale NATS client.
                }
            }

            var opts = _natsOptions.BuildNatsOpts();
            var client = new NatsClient(opts);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (cancellationToken.CanBeCanceled)
                {
                    await client.ConnectAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await client.ConnectAsync().ConfigureAwait(false);
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
                    throw new ObjectDisposedException(nameof(NatsDriver));
                }

                Volatile.Write(ref _client, client);
                Name = $"NATS JetStream ({opts.Url})";
            }
            catch
            {
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore dispose errors on failed connect.
                }
                throw;
            }
        }
        finally
        {
            try { _connectLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client != null)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore dispose errors on dropped NATS connection.
            }
        }
    }

    public Task<IMessagingResult> Execute(IMessagingCommand? command, CancellationToken cancellationToken = default)
        => command is null
            ? Task.FromResult<IMessagingResult>(NatsWrapperResult.Fail(EDbError.Command))
            : ExecuteAsync(command, cancellationToken);

    public async Task<IMessagingResult> ExecuteAsync(IMessagingCommand command, CancellationToken cancellationToken = default)
    {
        if (command is not NatsJetStreamCommand natsCmd)
            return NatsWrapperResult.Fail(EDbError.Command);

        var client = Volatile.Read(ref _client);
        if (client is not { Connection.ConnectionState: NatsConnectionState.Open })
            return NatsWrapperResult.Fail(EDbError.Connection);

        long startTs = Stopwatch.GetTimestamp();
        try
        {
            var js = client.CreateJetStreamContext();

            switch (natsCmd.Operation)
            {
                case ENatsOperation.Publish:
                {
                    if (!NatsSubjectValidator.IsValidPublishSubject(natsCmd.Subject))
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    NatsHeaders? headers = null;
                    if (natsCmd.Headers is { Count: > 0 })
                    {
                        headers = new NatsHeaders();
                        foreach (var kv in natsCmd.Headers)
                            headers.Add(kv.Key, kv.Value);
                    }

                    var ack = await js.PublishAsync(
                        natsCmd.Subject,
                        natsCmd.Payload ?? Array.Empty<byte>(),
                        headers: headers,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    ack.EnsureSuccess();

                    return new NatsWrapperResult([
                        new NatsMessageRecord
                        {
                            Subject = natsCmd.Subject,
                            Stream = ack.Stream,
                            Sequence = ack.Seq,
                            Duplicate = ack.Duplicate,
                            Payload = natsCmd.Payload
                        }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.CorePublish:
                {
                    if (!NatsSubjectValidator.IsValidPublishSubject(natsCmd.Subject))
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    NatsHeaders? headers = null;
                    if (natsCmd.Headers is { Count: > 0 })
                    {
                        headers = new NatsHeaders();
                        foreach (var kv in natsCmd.Headers)
                            headers.Add(kv.Key, kv.Value);
                    }

                    await client.PublishAsync(
                        natsCmd.Subject,
                        natsCmd.Payload ?? Array.Empty<byte>(),
                        headers: headers,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    return new NatsWrapperResult([
                        new NatsMessageRecord { Subject = natsCmd.Subject, Payload = natsCmd.Payload }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.StreamConfig:
                {
                    var spec = natsCmd.StreamSpec;
                    if (spec == null || string.IsNullOrWhiteSpace(spec.StreamName) || spec.Subjects.Length == 0)
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    foreach (var s in spec.Subjects)
                    {
                        if (!NatsSubjectValidator.IsValidSubjectFilter(s))
                            return NatsWrapperResult.Fail(EDbError.CommandParam);
                    }

                    var retention = spec.Retention switch
                    {
                        ENatsRetentionPolicy.Interest => StreamConfigRetention.Interest,
                        ENatsRetentionPolicy.WorkQueue => StreamConfigRetention.Workqueue,
                        _ => StreamConfigRetention.Limits
                    };

                    var cfg = new StreamConfig(spec.StreamName, spec.Subjects)
                    {
                        NumReplicas = spec.Replicas,
                        MaxAge = spec.MaxAge,
                        MaxBytes = spec.MaxBytes,
                        Retention = retention
                    };

                    var stream = await js.CreateStreamAsync(cfg, cancellationToken).ConfigureAwait(false);
                    return new NatsWrapperResult([
                        new NatsMessageRecord
                        {
                            Stream = stream.Info.Config.Name,
                            Subject = string.Join(",", spec.Subjects)
                        }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.Consume:
                {
                    if (string.IsNullOrWhiteSpace(natsCmd.StreamName) || string.IsNullOrWhiteSpace(natsCmd.ConsumerName))
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    var consumer = await js.CreateOrUpdateConsumerAsync(
                        natsCmd.StreamName,
                        new ConsumerConfig(natsCmd.ConsumerName),
                        cancellationToken).ConfigureAwait(false);

                    var records = new List<NatsMessageRecord>();
                    var fetchOpts = new NatsJSFetchOpts
                    {
                        MaxMsgs = Math.Max(1, natsCmd.MaxMessages),
                        Expires = natsCmd.FetchTimeout
                    };

                    await foreach (var msg in consumer.FetchAsync<byte[]>(fetchOpts, cancellationToken: cancellationToken))
                    {
                        records.Add(new NatsMessageRecord
                        {
                            Subject = msg.Subject,
                            Stream = natsCmd.StreamName,
                            Sequence = msg.Metadata?.Sequence.Stream ?? 0,
                            Payload = msg.Data
                        });
                        await msg.AckAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    return new NatsWrapperResult(records)
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.KvPut:
                {
                    if (string.IsNullOrWhiteSpace(natsCmd.BucketName) || string.IsNullOrWhiteSpace(natsCmd.Key))
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    var kvCtx = client.CreateKeyValueStoreContext();
                    var store = await kvCtx.CreateStoreAsync(new NatsKVConfig(natsCmd.BucketName), cancellationToken).ConfigureAwait(false);
                    var rev = await store.PutAsync(natsCmd.Key, natsCmd.Payload ?? Array.Empty<byte>(), cancellationToken: cancellationToken).ConfigureAwait(false);

                    return new NatsWrapperResult([
                        new NatsMessageRecord
                        {
                            Stream = natsCmd.BucketName,
                            Key = natsCmd.Key,
                            Sequence = rev,
                            Payload = natsCmd.Payload
                        }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.KvGet:
                {
                    if (string.IsNullOrWhiteSpace(natsCmd.BucketName) || string.IsNullOrWhiteSpace(natsCmd.Key))
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    var kvCtx = client.CreateKeyValueStoreContext();
                    var store = await kvCtx.GetStoreAsync(natsCmd.BucketName, cancellationToken).ConfigureAwait(false);
                    var entry = await store.GetEntryAsync<byte[]>(natsCmd.Key, cancellationToken: cancellationToken).ConfigureAwait(false);

                    return new NatsWrapperResult(
                        [
                            new NatsMessageRecord
                            {
                                Stream = natsCmd.BucketName,
                                Key = entry.Key,
                                Sequence = entry.Revision,
                                Payload = entry.Value
                            }
                        ],
                        entry.Value)
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.KvDelete:
                {
                    if (string.IsNullOrWhiteSpace(natsCmd.BucketName) || string.IsNullOrWhiteSpace(natsCmd.Key))
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    var kvCtx = client.CreateKeyValueStoreContext();
                    var store = await kvCtx.GetStoreAsync(natsCmd.BucketName, cancellationToken).ConfigureAwait(false);
                    await store.DeleteAsync(natsCmd.Key, cancellationToken: cancellationToken).ConfigureAwait(false);

                    return new NatsWrapperResult([
                        new NatsMessageRecord { Stream = natsCmd.BucketName, Key = natsCmd.Key }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.ObjectStorePut:
                {
                    if (string.IsNullOrWhiteSpace(natsCmd.BucketName) || string.IsNullOrWhiteSpace(natsCmd.Key) || natsCmd.Payload == null)
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    var objCtx = client.CreateObjectStoreContext();
                    var store = await objCtx.CreateObjectStoreAsync(new NatsObjConfig(natsCmd.BucketName), cancellationToken).ConfigureAwait(false);
                    var meta = await store.PutAsync(natsCmd.Key, natsCmd.Payload, cancellationToken: cancellationToken).ConfigureAwait(false);

                    return new NatsWrapperResult([
                        new NatsMessageRecord
                        {
                            Stream = natsCmd.BucketName,
                            Key = meta.Name,
                            Payload = natsCmd.Payload
                        }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case ENatsOperation.ObjectStoreGet:
                {
                    if (string.IsNullOrWhiteSpace(natsCmd.BucketName) || string.IsNullOrWhiteSpace(natsCmd.Key))
                        return NatsWrapperResult.Fail(EDbError.CommandParam);

                    var objCtx = client.CreateObjectStoreContext();
                    var store = await objCtx.GetObjectStoreAsync(natsCmd.BucketName, cancellationToken).ConfigureAwait(false);
                    var bytes = await store.GetBytesAsync(natsCmd.Key, cancellationToken).ConfigureAwait(false);

                    return new NatsWrapperResult(
                        [new NatsMessageRecord { Stream = natsCmd.BucketName, Key = natsCmd.Key, Payload = bytes }],
                        bytes)
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                default:
                    return NatsWrapperResult.Fail(EDbError.NatsExecute);
            }
        }
        catch (Exception ex)
        {
            return NatsWrapperResult.Fail(ex);
        }
        finally
        {
            _natsOptions.ResetSessionTimeout();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var client = Interlocked.Exchange(ref _client, null);
        if (client != null)
        {
            try
            {
                Task.Run(() => client.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Ignore bounded teardown errors on synchronous dispose.
            }
        }

        try { _connectLock.Dispose(); } catch { }
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await DisconnectAsync().ConfigureAwait(false);
        try { _connectLock.Dispose(); } catch { }
        GC.SuppressFinalize(this);
    }
}
