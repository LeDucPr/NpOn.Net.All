using System.Text.Json;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore;
using NpOn.LocalQueryCatalog;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Services;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MicroServices.Account.Service.NpOn.AccountService.Security;

internal static class AccountEdgeSnapshotMapper
{
    public static EdgeAuthSnapshotModel ToPlatformModel(EdgeAuthSnapshotRModel source)
    {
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

    public static AccountPermissionControllerAddOrChangeCommand[] ToControllerCommands(
        PermissionCatalogSyncBatch batch)
    {
        return batch.Entries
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
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
}

/// <summary>
/// In-process <see cref="IEdgeAuthSnapshotClient"/> for <c>AccountService</c>,
/// hydrating L1 <see cref="ITokenRevocationCache"/>, <see cref="IEdgePermissionEvaluator"/>,
/// and <see cref="IJwksKeyProvider"/> directly from <see cref="IAccountAuthSnapshotStore"/>
/// and <see cref="AsymmetricJwtTokenIssuer"/> without self-HTTP loopback calls.
/// </summary>
public sealed class InProcessAccountEdgeAuthSnapshotClient(
    IServiceScopeFactory scopeFactory,
    AsymmetricJwtTokenIssuer jwtIssuer,
    IJwksKeyProvider jwksKeyProvider) : IEdgeAuthSnapshotClient
{
    public async Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(
        long? knownCatalogVersion = null,
        CancellationToken cancellationToken = default)
    {
        _ = knownCatalogVersion;
        jwksKeyProvider.UpdateKeys(jwtIssuer.GetPublicSigningKeys());

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAccountAuthSnapshotStore snapshotStore = scope.ServiceProvider.GetRequiredService<IAccountAuthSnapshotStore>();
        EdgeAuthSnapshotRModel snapshot = await snapshotStore.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return AccountEdgeSnapshotMapper.ToPlatformModel(snapshot);
    }
}

/// <summary>
/// In-process <see cref="IPermissionCatalogSyncTransport"/> invoking <see cref="IAccountPermissionService"/>
/// directly inside <c>AccountService</c>.
/// </summary>
public sealed class InProcessPermissionCatalogSyncTransport(
    IServiceScopeFactory scopeFactory) : IPermissionCatalogSyncTransport
{
    public async Task<bool> SyncCatalogAsync(
        PermissionCatalogSyncBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Entries.Count == 0)
            return true;

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IAccountPermissionService permissionService =
            scope.ServiceProvider.GetRequiredService<IAccountPermissionService>();

        AccountPermissionControllerAddOrChangeCommand[] commands =
            AccountEdgeSnapshotMapper.ToControllerCommands(batch);

        CommonResponse<bool> res = await permissionService
            .SyncPermissionWithController(commands)
            .ConfigureAwait(false);

        return res.Status && res.Data;
    }
}

/// <summary>
/// RabbitMQ fanout transport for <c>AccountService</c>'s own L1 Edge auth cache using a per-pod named queue
/// (<c>autoDelete=true</c>, <c>x-expires=300000</c>, DLX <c>npon.edge.auth.invalidation.dlx</c>).
/// </summary>
public sealed class AccountRabbitMqEdgeAuthInvalidationTransport(
    IRabbitMqConnection rabbitMqConnection,
    IConfiguration? configuration = null,
    ILogger<AccountRabbitMqEdgeAuthInvalidationTransport>? logger = null) : IEdgeAuthInvalidationTransport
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

    private readonly ILogger<AccountRabbitMqEdgeAuthInvalidationTransport> _logger =
        logger ?? NullLogger<AccountRabbitMqEdgeAuthInvalidationTransport>.Instance;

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
                    _logger.LogWarning(ex, "AccountService RabbitMQ edge auth invalidation loop failed; retrying.");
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
                    EdgeAuthInvalidationEvent? ev = JsonSerializer.Deserialize<EdgeAuthInvalidationEvent>(
                        ea.Body.Span,
                        JsonOptions);
                    if (ev is not null)
                    {
                        await onInvalidation(ev, cancellationToken).ConfigureAwait(false);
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
            _logger.LogWarning("AccountService edge auth fanout consumer channel closed ({ReplyText}).", args.ReplyText);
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
/// Readiness check verifying that <see cref="ILocalQueryCatalogClient"/> loaded its queries
/// and startup PostgreSQL schema bootstrap (if enabled) succeeded.
/// </summary>
public sealed class AccountServiceReadinessCheck(
    ILocalQueryCatalogClient catalogClient,
    AccountSchemaBootstrapState bootstrapState) : IReadinessCheck
{
    public string Name => "AccountService";

    public ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (catalogClient.Count <= 0)
            return ValueTask.FromResult(ReadinessCheckResult.Unready(Name, "LocalQueryCatalog is empty."));

        if (!bootstrapState.IsReady)
            return ValueTask.FromResult(ReadinessCheckResult.Unready(
                Name,
                bootstrapState.LastError ?? "PostgreSQL schema bootstrap has not completed."));

        return ValueTask.FromResult(ReadinessCheckResult.Ready(
            Name,
            $"CatalogQueries={catalogClient.Count}"));
    }
}
