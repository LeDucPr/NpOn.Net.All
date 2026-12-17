using System.Diagnostics;
using System.Text;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectCachings;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Commands;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Results;
using NetMQ;
using NetMQ.Sockets;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.Connections;

public class ZeroMqDriver : IMessagingDriver
{
    private const byte FrameFlagRequest = 0;
    private const byte FrameFlagReply = 1;
    private const byte FrameFlagReplyError = 2;
    private const int DefaultHighWatermark = 10_000;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(5);

    private NetMQSocket? _socket;
    private NetMQPoller? _poller;
    private NetMQQueue<NetMQMessage>? _sendQueue;
    private bool _isServerMode;
    private volatile bool _isConnected;

    protected readonly IObjectPool<ZeroMqResultSetWrapper>? ResultSetPool;

    public string Name { get; private set; } = "NpOn-V3.ZeroMqDriver";
    public string Version { get; private set; } = "4.0.4.5";
    public IMessagingConnectOptions Options { get; }

    // Strict NetMQ thread-affinity: never read socket.Options cross-thread.
    public bool IsConnected => _isConnected;
    public bool IsValidSession => _isConnected;

    private readonly WrapperCacheStore<string, Func<string, Task<string>>> _callbacks = new();
    private readonly WrapperCacheStore<string, TaskCompletionSource<IMessagingResult>> _pendingRequests = new();

    public ZeroMqDriver(IMessagingConnectOptions option, IObjectPoolStore? objectPoolStore = null)
    {
        Options = option ?? throw new ArgumentNullException(nameof(option));
        if (objectPoolStore != null)
        {
            ResultSetPool = objectPoolStore.GetPool(() => new ZeroMqResultSetWrapper());
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_isConnected) return;

        await DisconnectAsync(cancellationToken).ConfigureAwait(false);

        _isServerMode = Options is ZeroMqConnectOption zOpt && zOpt.IsServerMode;
        string identityId = IndexerMode.CreateGuid().ToString("N");

        _socket = _isServerMode ? new RouterSocket() : new DealerSocket();
        _socket.Options.Linger = TimeSpan.Zero;
        _socket.Options.SendHighWatermark = DefaultHighWatermark;
        _socket.Options.ReceiveHighWatermark = DefaultHighWatermark;

        if (!_isServerMode)
        {
            _socket.Options.Identity = Encoding.UTF8.GetBytes(identityId);
        }

        _sendQueue = new NetMQQueue<NetMQMessage>();
        _poller = new NetMQPoller { _socket, _sendQueue };

        _socket.ReceiveReady += OnReceiveReady;
        _sendQueue.ReceiveReady += OnSendReady;

        const int retryCount = 3;
        Exception? lastException = null;

        for (int i = 0; i < retryCount; i++)
        {
            try
            {
                if (Options.ConnectionString != null)
                {
                    if (_isServerMode)
                        _socket.Bind(Options.ConnectionString);
                    else
                        _socket.Connect(Options.ConnectionString);
                }

                lastException = null;
                break;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (i < retryCount - 1)
                {
                    var delay = TimeSpan.FromSeconds(Math.Pow(2, i + 1));
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (lastException != null)
        {
            await DisconnectAsync(cancellationToken).ConfigureAwait(false);
            throw lastException;
        }

        Version = "4.0.4.5";
        Name = $"NpOn-V3.ZeroMqDriver.{(_isServerMode ? "Router" : "Dealer")}.{identityId[..8]}";

        _isConnected = true;
        _poller.RunAsync();
    }

    /// <summary>
    /// Native multi-frame binary layout (zero double-JSON envelope):
    /// Dealer (client): [MsgId, Channel, PayloadBytes, Flags]
    /// Router (server): [ClientIdentity, MsgId, Channel, PayloadBytes, Flags]
    /// </summary>
    private static NetMQMessage BuildWireMessage(
        byte[]? clientIdentity,
        string msgId,
        string channel,
        string? payload,
        byte flags)
    {
        var netMsg = new NetMQMessage(clientIdentity != null ? 5 : 4);
        if (clientIdentity != null)
        {
            netMsg.Append(clientIdentity);
        }

        netMsg.Append(Encoding.UTF8.GetBytes(msgId));
        netMsg.Append(Encoding.UTF8.GetBytes(channel));
        netMsg.Append(string.IsNullOrEmpty(payload) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(payload));
        netMsg.Append(new[] { flags });
        return netMsg;
    }

    private void OnReceiveReady(object? sender, NetMQSocketEventArgs e)
    {
        try
        {
            var msg = e.Socket.ReceiveMultipartMessage();
            int offset = _isServerMode ? 1 : 0;
            int minFrames = offset + 3; // [Identity?], MsgId, Channel, PayloadBytes, [Flags?]
            if (msg.FrameCount < minFrames)
                return;

            byte[]? clientIdentity = _isServerMode ? msg[0].ToByteArray(copy: true) : null;
            string msgId = msg[offset].ConvertToString(Encoding.UTF8);
            string channel = msg[offset + 1].ConvertToString(Encoding.UTF8);
            string payload = msg[offset + 2].ConvertToString(Encoding.UTF8);
            byte flags = msg.FrameCount > offset + 3 && msg[offset + 3].BufferSize > 0
                ? msg[offset + 3].Buffer[0]
                : FrameFlagRequest;

            bool isReply = flags == FrameFlagReply || flags == FrameFlagReplyError;
            bool isError = flags == FrameFlagReplyError;

            if (isReply)
            {
                if (_pendingRequests.TryRemove(msgId, out var tcs) && tcs != null)
                {
                    if (isError)
                    {
                        tcs.TrySetResult(CreateFailResult(new Exception(payload)));
                    }
                    else
                    {
                        var wrapper = ResultSetPool?.Get() ?? new ZeroMqResultSetWrapper();
                        if (ResultSetPool != null) wrapper.Reset();
                        wrapper.Init(payload);
                        if (ResultSetPool != null) wrapper.ReturnToPool = w => ResultSetPool.Return(w);
                        tcs.TrySetResult(wrapper);
                    }
                }
            }
            else
            {
                if (_callbacks.TryGetValue(channel, out var handler) && handler != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var responsePayload = await handler(payload).ConfigureAwait(false);
                            var replyNetMsg = BuildWireMessage(
                                clientIdentity, msgId, channel, responsePayload, FrameFlagReply);
                            TryEnqueueSend(replyNetMsg);
                        }
                        catch (Exception ex)
                        {
                            var errorNetMsg = BuildWireMessage(
                                clientIdentity, msgId, channel, ex.Message, FrameFlagReplyError);
                            TryEnqueueSend(errorNetMsg);
                        }
                    });
                }
                else
                {
                    var notFoundNetMsg = BuildWireMessage(
                        clientIdentity, msgId, channel,
                        $"No ZeroMQ handler registered for channel '{channel}'.",
                        FrameFlagReplyError);
                    TryEnqueueSend(notFoundNetMsg);
                }
            }
        }
        catch
        {
            // Keep poller thread alive on malformed frame or transient socket error.
        }
    }

    private void TryEnqueueSend(NetMQMessage netMsg)
    {
        if (!_isConnected)
            return;

        try
        {
            _sendQueue?.Enqueue(netMsg);
        }
        catch (ObjectDisposedException)
        {
            // Driver is shutting down.
        }
    }

    private void OnSendReady(object? sender, NetMQQueueEventArgs<NetMQMessage> e)
    {
        try
        {
            while (e.Queue.TryDequeue(out var msg, TimeSpan.Zero))
            {
                _socket?.SendMultipartMessage(msg);
            }
        }
        catch
        {
            // Keep poller thread alive on transient send error.
        }
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _isConnected = false;

        if (_poller != null)
        {
            try
            {
                if (_poller.IsRunning)
                {
                    _poller.Stop();
                }
            }
            catch
            {
                // Ignore if already stopped.
            }

            try { _poller.Dispose(); } catch { }
            _poller = null;
        }

        if (_sendQueue != null)
        {
            _sendQueue.ReceiveReady -= OnSendReady;
            try { _sendQueue.Dispose(); } catch { }
            _sendQueue = null;
        }

        if (_socket != null)
        {
            _socket.ReceiveReady -= OnReceiveReady;
            try { _socket.Close(); } catch { }
            try { _socket.Dispose(); } catch { }
            _socket = null;
        }

        foreach (var tcs in _pendingRequests.Values)
        {
            tcs.TrySetCanceled();
        }

        _pendingRequests.Clear();

        return Task.CompletedTask;
    }

    public Task<IMessagingResult> Execute(IMessagingCommand? command, CancellationToken cancellationToken = default)
        => command is null
            ? Task.FromResult(CreateFailResult(EDbError.Command))
            : ExecuteAsync(command, cancellationToken);

    public async Task<IMessagingResult> ExecuteAsync(IMessagingCommand command, CancellationToken cancellationToken = default)
    {
        if (!_isConnected || _sendQueue == null)
            return CreateFailResult(EDbError.Connection);

        if (command is ZeroMqCommand zmqCmd && zmqCmd.Callback != null)
        {
            _callbacks[zmqCmd.CommandText] = zmqCmd.Callback;
            return CreateSuccessResult();
        }

        long startTs = Stopwatch.GetTimestamp();
        const int retryCount = 1;
        Exception? lastException = null;

        for (int i = 0; i < retryCount; i++)
        {
            try
            {
                var result = await ExecuteInternal(command, cancellationToken).ConfigureAwait(false);
                if (result is ZeroMqResultSetWrapper wrapper)
                {
                    wrapper.ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
                }
                return result;
            }
            catch (Exception ex) when (ex is NetMQException or TaskCanceledException or TimeoutException)
            {
                lastException = ex;
                if (i < retryCount - 1)
                {
                    var delay = TimeSpan.FromSeconds(Math.Pow(2, i + 1));
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return CreateFailResult(lastException ?? new Exception("Unknown error during ZeroMQ execution"));
    }

    private async Task<IMessagingResult> ExecuteInternal(IMessagingCommand command, CancellationToken cancellationToken)
    {
        if (command is ZeroMqCommand zcmd)
        {
            var msgId = zcmd.MessageId ?? IndexerMode.CreateGuid().ToString("N");
            byte flags = zcmd.IsReply ? FrameFlagReply : FrameFlagRequest;
            var netMsg = BuildWireMessage(null, msgId, zcmd.CommandText, zcmd.Payload, flags);

            if (zcmd.IsReply)
            {
                TryEnqueueSend(netMsg);
                return CreateSuccessResult();
            }

            var tcs = new TaskCompletionSource<IMessagingResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRequests[msgId] = tcs;

            TryEnqueueSend(netMsg);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DefaultRequestTimeout);
            var timeoutTask = Task.Delay(DefaultRequestTimeout, timeoutCts.Token);
            var completedTask = await Task.WhenAny(tcs.Task, timeoutTask).ConfigureAwait(false);

            if (completedTask == timeoutTask)
            {
                _pendingRequests.TryRemove(msgId, out _);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("ZeroMQ request timed out");
            }

            await timeoutCts.CancelAsync().ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }

        string msgIdFallback = IndexerMode.CreateGuid().ToString("N");
        string payloadText = command.Payload.IsEmpty
            ? string.Empty
            : Encoding.UTF8.GetString(command.Payload.Span);
        var rawMsg = BuildWireMessage(null, msgIdFallback, command.Topic ?? command.CommandText, payloadText, FrameFlagRequest);
        TryEnqueueSend(rawMsg);
        return CreateSuccessResult();
    }

    public void Dispose()
    {
        DisconnectAsync().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    #region private

    protected IMessagingResult CreateFailResult(EDbError error)
    {
        var wrapper = ResultSetPool?.Get() ?? new ZeroMqResultSetWrapper();
        if (ResultSetPool != null) wrapper.Reset();
        wrapper.SetFail(error);
        if (ResultSetPool != null) wrapper.ReturnToPool = w => ResultSetPool.Return(w);
        return wrapper;
    }

    protected IMessagingResult CreateFailResult(Exception ex)
    {
        var wrapper = ResultSetPool?.Get() ?? new ZeroMqResultSetWrapper();
        if (ResultSetPool != null) wrapper.Reset();
        wrapper.SetFail(ex);
        if (ResultSetPool != null) wrapper.ReturnToPool = w => ResultSetPool.Return(w);
        return wrapper;
    }

    protected IMessagingResult CreateSuccessResult()
    {
        var wrapper = ResultSetPool?.Get() ?? new ZeroMqResultSetWrapper();
        if (ResultSetPool != null)
            wrapper.Reset();
        wrapper.Init("OK");
        wrapper.SetSuccess();
        if (ResultSetPool != null)
            wrapper.ReturnToPool = w => ResultSetPool.Return(w);
        return wrapper;
    }

    #endregion private
}
