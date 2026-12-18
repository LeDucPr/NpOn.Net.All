using System.Diagnostics;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.MqttExtCm.Commands;
using Common.Infrastructures.NpOn.MqttExtCm.Results;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using NpOnMqttTopicValidator = Common.Infrastructures.NpOn.MqttExtCm.Results.MqttTopicValidator;

namespace Common.Infrastructures.NpOn.MqttExtCm.Connections;

public class MqttDriver : IMessagingDriver
{
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private IMqttClient? _client;
    private readonly MqttConnectOptions _mqttOptions;
    private int _disposed;

    public string Name { get; private set; } = "NpOn-V3.MqttDriver";
    public string Version { get; private set; } = "5.0";
    public bool IsConnected => _client is { IsConnected: true };
    public bool IsValidSession => IsConnected;
    public IMessagingConnectOptions Options => _mqttOptions;

    public MqttDriver(IMessagingConnectOptions option)
    {
        _mqttOptions = option as MqttConnectOptions
                       ?? throw new ArgumentException($"Expected {nameof(MqttConnectOptions)}.", nameof(option));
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
                    stale.Dispose();
                }
                catch
                {
                    // Ignore errors disposing stale MQTT client.
                }
            }

            var factory = new MqttFactory();
            var client = factory.CreateMqttClient();
            var options = _mqttOptions.BuildMqttNetOptions();
            try
            {
                await client.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    try { client.Dispose(); } catch { }
                    throw new ObjectDisposedException(nameof(MqttDriver));
                }

                Volatile.Write(ref _client, client);
                Name = $"EMQX/MQTT 5.0 ({_mqttOptions.BrokerHost}:{_mqttOptions.BrokerPort})";
            }
            catch
            {
                try
                {
                    client.Dispose();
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
                if (client.IsConnected)
                    await client.DisconnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore disconnect errors on dropped broker connection.
            }
            finally
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                    // Ignore dispose errors.
                }
            }
        }
    }

    public Task<IMessagingResult> Execute(IMessagingCommand? command, CancellationToken cancellationToken = default)
        => command is null
            ? Task.FromResult<IMessagingResult>(MqttWrapperResult.Fail(EDbError.Command))
            : ExecuteAsync(command, cancellationToken);

    public async Task<IMessagingResult> ExecuteAsync(IMessagingCommand command, CancellationToken cancellationToken = default)
    {
        if (command is not MqttMessageCommand mqttCmd)
            return MqttWrapperResult.Fail(EDbError.Command);

        var client = Volatile.Read(ref _client);
        if (client is not { IsConnected: true })
            return MqttWrapperResult.Fail(EDbError.Connection);

        long startTs = Stopwatch.GetTimestamp();
        try
        {
            switch (mqttCmd.Operation)
            {
                case EMqttOperation.Publish:
                {
                    if (!NpOnMqttTopicValidator.IsValidPublishTopic(mqttCmd.Topic))
                        return MqttWrapperResult.Fail(EDbError.CommandParam);

                    var msgBuilder = new MqttApplicationMessageBuilder()
                        .WithTopic(mqttCmd.Topic)
                        .WithPayload(mqttCmd.Payload ?? Array.Empty<byte>())
                        .WithQualityOfServiceLevel(MapQos(mqttCmd.Qos))
                        .WithRetainFlag(mqttCmd.Retain);

                    if (!string.IsNullOrWhiteSpace(mqttCmd.ContentType))
                        msgBuilder = msgBuilder.WithContentType(mqttCmd.ContentType);
                    if (!string.IsNullOrWhiteSpace(mqttCmd.ResponseTopic))
                        msgBuilder = msgBuilder.WithResponseTopic(mqttCmd.ResponseTopic);
                    if (mqttCmd.CorrelationData is { Length: > 0 })
                        msgBuilder = msgBuilder.WithCorrelationData(mqttCmd.CorrelationData);
                    if (mqttCmd.MessageExpiryIntervalSeconds.HasValue)
                        msgBuilder = msgBuilder.WithMessageExpiryInterval(mqttCmd.MessageExpiryIntervalSeconds.Value);
                    if (mqttCmd.UserProperties != null)
                    {
                        foreach (var kv in mqttCmd.UserProperties)
                            msgBuilder = msgBuilder.WithUserProperty(kv.Key, kv.Value);
                    }

                    var pubResult = await client.PublishAsync(msgBuilder.Build(), cancellationToken).ConfigureAwait(false);
                    return new MqttWrapperResult([
                        new MqttMessageRecord
                        {
                            Topic = mqttCmd.Topic,
                            Qos = mqttCmd.Qos,
                            Retain = mqttCmd.Retain,
                            ReasonCode = (int)pubResult.ReasonCode,
                            ReasonString = pubResult.ReasonString,
                            Payload = mqttCmd.Payload
                        }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case EMqttOperation.Subscribe:
                {
                    var filter = mqttCmd.TopicFilter ?? mqttCmd.Topic;
                    if (!NpOnMqttTopicValidator.IsValidTopicFilter(filter))
                        return MqttWrapperResult.Fail(EDbError.CommandParam);

                    var subResult = await client.SubscribeAsync(filter, MapQos(mqttCmd.Qos), cancellationToken).ConfigureAwait(false);
                    var first = subResult.Items.FirstOrDefault();
                    return new MqttWrapperResult([
                        new MqttMessageRecord
                        {
                            Topic = filter,
                            Qos = mqttCmd.Qos,
                            ReasonCode = first != null ? (int)first.ResultCode : 0,
                            ReasonString = subResult.ReasonString
                        }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case EMqttOperation.Unsubscribe:
                {
                    var filter = mqttCmd.TopicFilter ?? mqttCmd.Topic;
                    if (!NpOnMqttTopicValidator.IsValidTopicFilter(filter))
                        return MqttWrapperResult.Fail(EDbError.CommandParam);

                    var unsubResult = await client.UnsubscribeAsync(filter, cancellationToken).ConfigureAwait(false);
                    return new MqttWrapperResult([
                        new MqttMessageRecord
                        {
                            Topic = filter,
                            ReasonString = unsubResult.ReasonString
                        }
                    ])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                case EMqttOperation.Ping:
                {
                    await client.PingAsync(cancellationToken).ConfigureAwait(false);
                    return new MqttWrapperResult([new MqttMessageRecord { Topic = "$SYS/ping" }])
                    {
                        ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
                    };
                }

                default:
                    return MqttWrapperResult.Fail(EDbError.MqttExecute);
            }
        }
        catch (Exception ex)
        {
            return MqttWrapperResult.Fail(ex);
        }
        finally
        {
            _mqttOptions.ResetSessionTimeout();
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
                client.Dispose();
            }
            catch
            {
                // Ignore dispose errors on synchronous teardown.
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

    private static MqttQualityOfServiceLevel MapQos(EMqttQosLevel qos) => qos switch
    {
        EMqttQosLevel.AtMostOnce => MqttQualityOfServiceLevel.AtMostOnce,
        EMqttQosLevel.AtLeastOnce => MqttQualityOfServiceLevel.AtLeastOnce,
        EMqttQosLevel.ExactlyOnce => MqttQualityOfServiceLevel.ExactlyOnce,
        _ => MqttQualityOfServiceLevel.AtLeastOnce
    };
}
