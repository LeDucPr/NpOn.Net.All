using System.Text.Json;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Controllers.NpOn.SSO.Security;

/// <summary>
/// gRPC <see cref="IEdgeAuthSnapshotClient"/> delegating cold-start snapshot hydration
/// to <see cref="IAuthenticationService.GetEdgeAuthSnapshotAsync"/> in <c>NpOn.AccountService</c>.
/// </summary>
public sealed class GrpcEdgeAuthSnapshotClient(
    IServiceScopeFactory scopeFactory,
    ILogger<GrpcEdgeAuthSnapshotClient> logger) : IEdgeAuthSnapshotClient
{
    public async Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(
        long? knownCatalogVersion = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAuthenticationService? authService = scope.ServiceProvider.GetService<IAuthenticationService>();
        if (authService is null)
        {
            logger.LogWarning("IAuthenticationService is not registered; Edge auth snapshot sync skipped.");
            return null;
        }

        var request = new EdgeAuthSnapshotRequest
        {
            KnownCatalogVersion = knownCatalogVersion is > 0 ? knownCatalogVersion : null
        };

        CommonResponse<EdgeAuthSnapshotRModel> response =
            await authService.GetEdgeAuthSnapshotAsync(request).ConfigureAwait(false);
        if (!response.Status || response.Data is null)
        {
            logger.LogWarning(
                "GetEdgeAuthSnapshotAsync failed (Status={Status}, Errors={Errors}).",
                response.Status,
                string.Join(", ", response.ErrorMessages ?? []));
            return null;
        }

        EdgeAuthSnapshotRModel source = response.Data;
        return new EdgeAuthSnapshotModel
        {
            RevokedTokens = source.RevokedTokens
                .Select(static x => new RevokedTokenSnapshotItem
                {
                    SessionOrJwtId = x.SessionOrJwtId,
                    ExpiresUtc = EnsureUtc(x.ExpiresUtc)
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
            GeneratedUtc = EnsureUtc(source.GeneratedUtc),
            SnapshotSequence = source.SnapshotSequence
        };
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
}

/// <summary>
/// gRPC <see cref="IPermissionCatalogSyncTransport"/> delivering <c>NpOn.SSO</c>'s own gateway route
/// catalog batch via <see cref="IAccountPermissionService.SyncPermissionWithController"/>.
/// </summary>
public sealed class GrpcPermissionCatalogSyncTransport(
    IServiceScopeFactory scopeFactory,
    ILogger<GrpcPermissionCatalogSyncTransport> logger) : IPermissionCatalogSyncTransport
{
    public async Task<bool> SyncCatalogAsync(
        PermissionCatalogSyncBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();

        if (batch.Entries.Count == 0)
            return true;

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAccountPermissionService? permissionService = scope.ServiceProvider.GetService<IAccountPermissionService>();
        if (permissionService is null)
        {
            logger.LogWarning("IAccountPermissionService is not registered; SSO permission catalog sync deferred.");
            return false;
        }

        AccountPermissionControllerAddOrChangeCommand[] commands = batch.Entries
            .Select(e => new AccountPermissionControllerAddOrChangeCommand
            {
                HostCode = string.IsNullOrWhiteSpace(e.HostCode) ? batch.HostCode : e.HostCode,
                VersionId = e.VersionId == Guid.Empty ? batch.VersionId : e.VersionId,
                ControllerName = e.Code,
                Permission = (EPermission)e.Permission,
                RequiredPermission = e.RequiredPermission != 0 ? (EPermission)e.RequiredPermission : null,
                Description = e.Description
            })
            .ToArray();

        CommonResponse<bool> response = await permissionService
            .SyncPermissionWithController(commands)
            .ConfigureAwait(false);

        return response.Status && response.Data;
    }
}

/// <summary>
/// RabbitMQ fanout transport for <c>NpOn.SSO</c> using a per-pod named queue
/// (<c>autoDelete=true</c>, <c>x-expires=300000</c>, DLX <c>npon.edge.auth.invalidation.dlx</c>)
/// and snapshot resync on <c>BasicNack</c> or broker reconnect.
/// </summary>
public sealed class RabbitMqEdgeAuthInvalidationTransport(
    IRabbitMqConnection rabbitMqConnection,
    IConfiguration? configuration = null,
    ILogger<RabbitMqEdgeAuthInvalidationTransport>? logger = null) : IEdgeAuthInvalidationTransport
{
    private const int QueueExpireMs = 300_000;
    private const string DeadLetterExchangeName = "npon.edge.auth.invalidation.dlx";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _exchangeName =
        configuration?["Messaging:RabbitMq:ExchangeName"] is { Length: > 0 } configuredExchange
            ? configuredExchange.Trim()
            : AccountShareConstants.EdgeAuthInvalidationExchange;

    private readonly string _queueName =
        $"npon.edge.auth.invalidation.{SanitizeNodeName(Environment.MachineName)}.{Guid.CreateVersion7():N}";

    private readonly ILogger<RabbitMqEdgeAuthInvalidationTransport> _logger =
        logger ?? NullLogger<RabbitMqEdgeAuthInvalidationTransport>.Instance;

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
                    _logger.LogWarning(ex, "SSO RabbitMQ edge auth fanout loop failed; retrying.");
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
            _logger.LogWarning("SSO edge auth fanout consumer channel closed ({ReplyText}).", args.ReplyText);
            return Task.CompletedTask;
        };

        await channel.BasicConsumeAsync(
            queue: declared.QueueName,
            autoAck: false,
            consumer: consumer,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Subscribed to RabbitMQ fanout '{Exchange}' via per-pod queue '{Queue}'.",
            _exchangeName,
            declared.QueueName);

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
/// Readiness check for <c>NpOn.SSO</c> ensuring L1 revocation hydration, fresh snapshot window,
/// non-exceeded capacity, and at least one loaded JWKS signing key.
/// </summary>
public sealed class SsoEdgeReadinessCheck(
    ITokenRevocationCache revocationCache,
    IJwksKeyProvider jwksKeyProvider,
    IOptionsMonitor<EdgeSecurityOptions> securityOptions) : IReadinessCheck
{
    public string Name => "SsoEdgeAuth";

    public async ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!revocationCache.IsHydrated)
            return ReadinessCheckResult.Unready(Name, "L1 Edge auth snapshot is not yet hydrated.");

        if (revocationCache.IsCapacityExceeded)
            return ReadinessCheckResult.Unready(Name, "L1 revocation cache hard ceiling exceeded.");

        EdgeSecurityOptions opts = securityOptions.CurrentValue;
        if (opts.FailClosedOnStoreOutage)
        {
            DateTimeOffset? lastSynced = revocationCache.LastSyncedUtc;
            if (!lastSynced.HasValue ||
                (DateTimeOffset.UtcNow - lastSynced.Value).TotalSeconds > Math.Max(1, opts.MaxStaleWindowSeconds))
            {
                return ReadinessCheckResult.Unready(Name, "L1 Edge auth snapshot exceeds MaxStaleWindowSeconds.");
            }
        }

        var keys = await jwksKeyProvider.GetSigningKeysAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (keys.Count == 0)
            return ReadinessCheckResult.Unready(Name, "No JWKS public signing keys loaded.");

        return ReadinessCheckResult.Ready(Name, $"JwksKeys={keys.Count}");
    }
}
