using System.Text.Json;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.Extensions.Options;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Controllers.NpOn.SSO.Security;

/// <summary>
/// Hosted background service hydrating <see cref="ITokenRevocationCache"/> and <see cref="IEdgePermissionEvaluator"/>
/// via <see cref="IAuthenticationService.GetEdgeAuthSnapshotAsync"/> on startup, periodic refresh, and broker reconnect,
/// while consuming real-time <see cref="EdgeAuthInvalidationEvent"/> push messages from RabbitMQ fanout
/// <c>npon.edge.auth.invalidation</c>.
/// </summary>
public sealed class EdgeAuthSyncHostedService(
    IServiceScopeFactory scopeFactory,
    ITokenRevocationCache revocationCache,
    IEdgePermissionEvaluator permissionEvaluator,
    IEdgeAuthInvalidationSubscriber invalidationSubscriber,
    IOptions<EdgeSecurityOptions> securityOptions,
    ILogger<EdgeAuthSyncHostedService> logger,
    IRabbitMqConnection? rabbitMqConnection = null) : IHostedService, IMessagingConsumer, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _subscribeLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _syncLoopTask;
    private Task? _brokerLoopTask;
    private IChannel? _consumerChannel;
    private int _disposed;

    public string ProviderName => "RabbitMQ";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken runToken = _cts.Token;

        if (rabbitMqConnection is not null)
        {
            rabbitMqConnection.ReconnectedAsync += OnBrokerReconnectedAsync;
            _brokerLoopTask = Task.Run(() => RunBrokerSubscriptionLoopAsync(runToken), runToken);
        }

        _syncLoopTask = Task.Run(() => RunSnapshotSyncLoopAsync(runToken), runToken);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (rabbitMqConnection is not null)
        {
            rabbitMqConnection.ReconnectedAsync -= OnBrokerReconnectedAsync;
        }

        if (_cts is not null)
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        await CloseConsumerChannelAsync().ConfigureAwait(false);

        if (_syncLoopTask is not null)
        {
            await Task.WhenAny(_syncLoopTask, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken))
                .ConfigureAwait(false);
        }

        if (_brokerLoopTask is not null)
        {
            await Task.WhenAny(_brokerLoopTask, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken))
                .ConfigureAwait(false);
        }
    }

    public async Task StartConsumingAsync(
        string topic,
        Func<MessagingEnvelope, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(handler);

        if (rabbitMqConnection is null)
            return;

        await EnsureFanoutConsumerSubscribedAsync(
            exchangeName: topic,
            onBytes: async (payload, ct) =>
            {
                var envelope = new MessagingEnvelope
                {
                    Topic = topic,
                    Payload = payload
                };
                await handler(envelope, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SyncSnapshotOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!await _syncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            IAuthenticationService? authService = scope.ServiceProvider.GetService<IAuthenticationService>();
            if (authService is null)
            {
                logger.LogWarning("IAuthenticationService is not registered; Edge auth snapshot sync skipped.");
                return false;
            }

            var request = new EdgeAuthSnapshotRequest
            {
                KnownCatalogVersion = permissionEvaluator.CatalogVersion > 0
                    ? permissionEvaluator.CatalogVersion
                    : null
            };

            var response = await authService.GetEdgeAuthSnapshotAsync(request).ConfigureAwait(false);
            if (!response.Status || response.Data is null)
            {
                logger.LogWarning(
                    "GetEdgeAuthSnapshotAsync failed (Status={Status}, Errors={Errors}).",
                    response.Status,
                    string.Join(", ", response.ErrorMessages ?? []));
                return false;
            }

            EdgeAuthSnapshotModel snapshot = MapSnapshot(response.Data);
            await revocationCache.ApplySnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
            await permissionEvaluator.ApplyPermissionSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "Edge auth L1 snapshot hydrated: Revoked={RevokedCount}, Disabled={DisabledCount}, Overrides={OverrideCount}, CatalogVersion={CatalogVersion}.",
                snapshot.RevokedTokens.Count,
                snapshot.DisabledAccountIds.Count,
                snapshot.PermissionOverrides.Count,
                snapshot.CatalogVersion);

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Edge auth snapshot sync failed; retaining existing L1 state.");
            return false;
        }
        finally
        {
            try { _syncLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task RunSnapshotSyncLoopAsync(CancellationToken cancellationToken)
    {
        int retryDelaySeconds = 2;
        while (!cancellationToken.IsCancellationRequested)
        {
            bool synced = await SyncSnapshotOnceAsync(cancellationToken).ConfigureAwait(false);
            int maxStaleSeconds = Math.Max(1, securityOptions.Value.MaxStaleWindowSeconds);
            int refreshIntervalSeconds = Math.Clamp(Math.Max(1, maxStaleSeconds / 2), 1, 120);

            int waitSeconds = synced ? refreshIntervalSeconds : retryDelaySeconds;
            retryDelaySeconds = synced ? 2 : Math.Min(retryDelaySeconds * 2, 30);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunBrokerSubscriptionLoopAsync(CancellationToken cancellationToken)
    {
        if (rabbitMqConnection is null)
            return;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_consumerChannel is not { IsOpen: true })
                {
                    await EnsureFanoutConsumerSubscribedAsync(
                        AccountShareConstants.EdgeAuthInvalidationExchange,
                        HandleInvalidationPayloadAsync,
                        cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "RabbitMQ edge auth fanout subscription check failed; retrying.");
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

    private async Task OnBrokerReconnectedAsync()
    {
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        if (ct.IsCancellationRequested)
            return;

        logger.LogInformation("RabbitMQ reconnected; re-subscribing edge auth fanout and refreshing snapshot.");
        await CloseConsumerChannelAsync().ConfigureAwait(false);

        try
        {
            await EnsureFanoutConsumerSubscribedAsync(
                AccountShareConstants.EdgeAuthInvalidationExchange,
                HandleInvalidationPayloadAsync,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to re-subscribe edge auth fanout after reconnect.");
        }

        await SyncSnapshotOnceAsync(ct).ConfigureAwait(false);
    }

    private async Task EnsureFanoutConsumerSubscribedAsync(
        string exchangeName,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> onBytes,
        CancellationToken cancellationToken)
    {
        if (rabbitMqConnection is null)
            return;

        await _subscribeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_consumerChannel is { IsOpen: true })
                return;

            bool connected = await rabbitMqConnection.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            if (!connected)
                throw new InvalidOperationException("RabbitMQ connection is not available for edge auth invalidation.");

            IChannel channel = await rabbitMqConnection
                .CreateConsumerChannelAsync(consumerDispatchConcurrency: 4, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            await channel.ExchangeDeclareAsync(
                exchange: exchangeName,
                type: ExchangeType.Fanout,
                durable: true,
                autoDelete: false,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            QueueDeclareOk queueDeclare = await channel.QueueDeclareAsync(
                queue: string.Empty,
                durable: false,
                exclusive: true,
                autoDelete: true,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await channel.QueueBindAsync(
                queue: queueDeclare.QueueName,
                exchange: exchangeName,
                routingKey: string.Empty,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, ea) =>
            {
                try
                {
                    await onBytes(ea.Body, cancellationToken).ConfigureAwait(false);
                    if (channel.IsOpen)
                    {
                        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error processing EdgeAuthInvalidationEvent delivery.");
                    if (channel.IsOpen)
                    {
                        await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            };

            channel.ChannelShutdownAsync += (_, args) =>
            {
                if (ReferenceEquals(_consumerChannel, channel))
                {
                    _consumerChannel = null;
                }

                logger.LogWarning("Edge auth fanout consumer channel closed ({ReplyText}).", args.ReplyText);
                return Task.CompletedTask;
            };

            await channel.BasicConsumeAsync(
                queue: queueDeclare.QueueName,
                autoAck: false,
                consumer: consumer,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            _consumerChannel = channel;
            logger.LogInformation(
                "Subscribed to RabbitMQ fanout '{Exchange}' via exclusive queue '{Queue}'.",
                exchangeName,
                queueDeclare.QueueName);
        }
        finally
        {
            try { _subscribeLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task HandleInvalidationPayloadAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.IsEmpty)
            return;

        EdgeAuthInvalidationEvent? invalidation = JsonSerializer.Deserialize<EdgeAuthInvalidationEvent>(
            payload.Span,
            JsonOptions);

        if (invalidation is null)
            return;

        await invalidationSubscriber.HandleInvalidationAsync(invalidation, cancellationToken).ConfigureAwait(false);
    }

    private static EdgeAuthSnapshotModel MapSnapshot(EdgeAuthSnapshotRModel source)
    {
        return new EdgeAuthSnapshotModel
        {
            RevokedTokens = source.RevokedTokens
                .Select(static x => new RevokedTokenSnapshotItem
                {
                    SessionOrJwtId = x.SessionOrJwtId,
                    ExpiresUtc = ToUtcDateTime(x.ExpiresUtc)
                })
                .ToList(),
            DisabledAccountIds = [.. source.DisabledAccountIds],
            CatalogVersion = source.CatalogVersion,
            PermissionOverrides = source.PermissionOverrides
                .Select(static x => new AccountPermissionSnapshotItem
                {
                    AccountId = x.AccountId,
                    PermissionVersion = x.PermissionVersion,
                    Overrides = new Dictionary<string, bool>(x.Overrides, StringComparer.OrdinalIgnoreCase)
                })
                .ToList(),
            GeneratedUtc = ToUtcDateTime(source.GeneratedUtc)
        };
    }

    private static DateTime ToUtcDateTime(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();

    private static DateTime ToUtcDateTime(DateTimeOffset value) => value.UtcDateTime;

    private async Task CloseConsumerChannelAsync()
    {
        IChannel? ch = Interlocked.Exchange(ref _consumerChannel, null);
        if (ch is null)
            return;

        try { await ch.AbortAsync().ConfigureAwait(false); } catch { }
        try { await ch.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (rabbitMqConnection is not null)
        {
            rabbitMqConnection.ReconnectedAsync -= OnBrokerReconnectedAsync;
        }

        if (_cts is not null)
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }

        await CloseConsumerChannelAsync().ConfigureAwait(false);
        _syncLock.Dispose();
        _subscribeLock.Dispose();
    }
}
