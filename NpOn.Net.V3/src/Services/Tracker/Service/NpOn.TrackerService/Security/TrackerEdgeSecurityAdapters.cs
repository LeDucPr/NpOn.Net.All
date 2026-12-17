using System.Text.Json;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NpOn.Hosting.AspNetCore;
using NpOn.LocalQueryCatalog;
using NpOn.Security.Jwt;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MicroServices.Tracker.Service.NpOn.TrackerService.Security;

/// <summary>
/// RabbitMQ fanout transport for <c>NpOn.TrackerService</c> using a per-pod named queue
/// (<c>autoDelete=true</c>, <c>x-expires=300000</c>, DLX <c>npon.edge.auth.invalidation.dlx</c>)
/// and snapshot resync on <c>BasicNack</c> or broker reconnect.
/// </summary>
public sealed class TrackerRabbitMqEdgeAuthInvalidationTransport(
    IRabbitMqConnection rabbitMqConnection,
    IConfiguration? configuration = null,
    ILogger<TrackerRabbitMqEdgeAuthInvalidationTransport>? logger = null) : IEdgeAuthInvalidationTransport
{
    private const string DefaultExchangeName = "npon.edge.auth.invalidation";
    private const string DeadLetterExchangeName = "npon.edge.auth.invalidation.dlx";
    private const int QueueExpireMs = 300_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _exchangeName =
        configuration?["Messaging:RabbitMq:ExchangeName"] is { Length: > 0 } configuredExchange
            ? configuredExchange.Trim()
            : DefaultExchangeName;

    private readonly string _queueName =
        $"npon.edge.auth.invalidation.{SanitizeNodeName(Environment.MachineName)}.{Guid.CreateVersion7():N}";

    private readonly ILogger<TrackerRabbitMqEdgeAuthInvalidationTransport> _logger =
        logger ?? NullLogger<TrackerRabbitMqEdgeAuthInvalidationTransport>.Instance;

    public async Task RunAsync(
        Func<EdgeAuthInvalidationEvent, CancellationToken, ValueTask> onInvalidation,
        Func<CancellationToken, Task> onResyncRequested,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onInvalidation);
        ArgumentNullException.ThrowIfNull(onResyncRequested);

        IChannel? consumerChannel = null;
        Task ReconnectHandler()
        {
            IChannel? ch = Interlocked.Exchange(ref consumerChannel, null);
            if (ch is not null)
            {
                _ = Task.Run(async () =>
                {
                    try { await ch.AbortAsync().ConfigureAwait(false); } catch { }
                    try { await ch.DisposeAsync().ConfigureAwait(false); } catch { }
                });
            }

            _ = Task.Run(() => onResyncRequested(CancellationToken.None));
            return Task.CompletedTask;
        }

        rabbitMqConnection.ReconnectedAsync += ReconnectHandler;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (consumerChannel is not { IsOpen: true })
                    {
                        consumerChannel = await SubscribeAsync(
                            onInvalidation,
                            onResyncRequested,
                            ch =>
                            {
                                if (ReferenceEquals(consumerChannel, ch))
                                    Interlocked.Exchange(ref consumerChannel, null);
                            },
                            cancellationToken).ConfigureAwait(false);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "TrackerService RabbitMQ edge auth fanout loop failed; retrying.");
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            rabbitMqConnection.ReconnectedAsync -= ReconnectHandler;
            IChannel? ch = Interlocked.Exchange(ref consumerChannel, null);
            if (ch is not null)
            {
                try { await ch.AbortAsync().ConfigureAwait(false); } catch { }
                try { await ch.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task<IChannel> SubscribeAsync(
        Func<EdgeAuthInvalidationEvent, CancellationToken, ValueTask> onInvalidation,
        Func<CancellationToken, Task> onResyncRequested,
        Action<IChannel> onChannelClosed,
        CancellationToken cancellationToken)
    {
        bool connected = await rabbitMqConnection.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        if (!connected)
            throw new InvalidOperationException("RabbitMQ connection is not available for edge auth invalidation.");

        IChannel channel = await rabbitMqConnection
            .CreateConsumerChannelAsync(consumerDispatchConcurrency: 4, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await channel.ExchangeDeclareAsync(
            exchange: DeadLetterExchangeName,
            type: ExchangeType.Fanout,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await channel.ExchangeDeclareAsync(
            exchange: _exchangeName,
            type: ExchangeType.Fanout,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var queueArgs = new Dictionary<string, object?>
        {
            ["x-expires"] = QueueExpireMs,
            ["x-dead-letter-exchange"] = DeadLetterExchangeName
        };

        QueueDeclareOk declared = await channel.QueueDeclareAsync(
            queue: _queueName,
            durable: false,
            exclusive: false,
            autoDelete: true,
            arguments: queueArgs,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await channel.QueueBindAsync(
            queue: declared.QueueName,
            exchange: _exchangeName,
            routingKey: string.Empty,
            arguments: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                if (!ea.Body.IsEmpty)
                {
                    EdgeAuthInvalidationEvent? invalidation = JsonSerializer.Deserialize<EdgeAuthInvalidationEvent>(
                        ea.Body.Span,
                        JsonOptions);
                    if (invalidation is not null)
                    {
                        await onInvalidation(invalidation, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (channel.IsOpen)
                {
                    await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error processing EdgeAuthInvalidationEvent delivery; triggering snapshot resync.");
                if (channel.IsOpen)
                {
                    await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken)
                        .ConfigureAwait(false);
                }

                _ = Task.Run(() => onResyncRequested(CancellationToken.None));
            }
        };

        channel.ChannelShutdownAsync += (_, args) =>
        {
            onChannelClosed(channel);
            _logger.LogWarning("TrackerService edge auth fanout consumer channel closed ({ReplyText}).", args.ReplyText);
            return Task.CompletedTask;
        };

        await channel.BasicConsumeAsync(
            queue: declared.QueueName,
            autoAck: false,
            consumer: consumer,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return channel;
    }

    private static string SanitizeNodeName(string machineName)
    {
        if (string.IsNullOrWhiteSpace(machineName))
            return "pod";
        return new string(machineName
            .Where(static c => char.IsLetterOrDigit(c) || c is '-' or '_')
            .ToArray());
    }
}

/// <summary>
/// Readiness check verifying that <see cref="ILocalQueryCatalogClient"/> loaded its ClickHouse queries.
/// </summary>
public sealed class TrackerServiceReadinessCheck(ILocalQueryCatalogClient catalogClient) : IReadinessCheck
{
    public string Name => "TrackerService";

    public ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        return catalogClient.Count > 0
            ? ValueTask.FromResult(ReadinessCheckResult.Ready(Name, $"CatalogQueries={catalogClient.Count}"))
            : ValueTask.FromResult(ReadinessCheckResult.Unready(Name, "LocalQueryCatalog is empty."));
    }
}
