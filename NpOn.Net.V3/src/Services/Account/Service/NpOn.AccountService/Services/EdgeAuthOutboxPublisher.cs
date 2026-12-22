using System.Runtime.CompilerServices;
using System.Text.Json;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using NpOn.Security.Jwt;
using RabbitMQ.Client;
using Common.Extensions.NpOn.Saga.Ports;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

/// <summary>
/// Publishes cross-service invalidation outbox records to the RabbitMQ fanout exchange
/// <c>npon.edge.auth.invalidation</c> consumed by Edge Gateways and gRPC microservices.
/// </summary>
public static class EdgeAuthOutboxPublisher
{
    private sealed class ExchangeDeclareState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Declared;
    }

    private static readonly ConditionalWeakTable<IRabbitMqConnection, ExchangeDeclareState> DeclareStates = new();

    public static void RegisterEdgeAuthPublishers(
        SagaOutboxRelayOptions options,
        IRabbitMqConnection? rabbitMqConnection)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (rabbitMqConnection == null)
        {
            return;
        }

        options.RegisterCustomPublisher(
            nameof(EdgeAuthInvalidationEvent),
            (record, _, ct) => PublishRawJsonToFanoutAsync(rabbitMqConnection, record, ct));

        options.RegisterCustomPublisher(
            nameof(SessionRevokedEvent),
            (record, _, ct) =>
            {
                EdgeAuthInvalidationEvent? edgeEvent = BuildEdgeEventFromOutboxRecord(record);
                return edgeEvent == null
                    ? Task.CompletedTask
                    : PublishEventToFanoutAsync(rabbitMqConnection, edgeEvent, record, ct);
            });

        options.RegisterCustomPublisher(
            nameof(AccountDisabledEvent),
            (record, _, ct) =>
            {
                EdgeAuthInvalidationEvent? edgeEvent = BuildEdgeEventFromOutboxRecord(record);
                return edgeEvent == null
                    ? Task.CompletedTask
                    : PublishEventToFanoutAsync(rabbitMqConnection, edgeEvent, record, ct);
            });

        options.RegisterCustomPublisher(
            nameof(PermissionUpdatedEvent),
            (record, _, ct) =>
            {
                EdgeAuthInvalidationEvent? edgeEvent = BuildEdgeEventFromOutboxRecord(record);
                return edgeEvent == null
                    ? Task.CompletedTask
                    : PublishEventToFanoutAsync(rabbitMqConnection, edgeEvent, record, ct);
            });
    }

    public static EdgeAuthInvalidationEvent? BuildEdgeEventFromOutboxRecord(SagaOutboxRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        DateTime publishNowUtc = DateTime.UtcNow;

        switch (record.EventType)
        {
            case nameof(EdgeAuthInvalidationEvent):
            {
                EdgeAuthInvalidationEvent? ev = JsonSerializer.Deserialize<EdgeAuthInvalidationEvent>(
                    string.IsNullOrWhiteSpace(record.PayloadJson) ? "{}" : record.PayloadJson);
                return ev == null ? null : RefreshOccurredUtc(ev, publishNowUtc);
            }
            case nameof(SessionRevokedEvent):
            {
                SessionRevokedEvent? ev = JsonMode.FromJson<SessionRevokedEvent>(record.PayloadJson);
                if (ev == null)
                    return null;

                return RefreshOccurredUtc(new EdgeAuthInvalidationEvent
                {
                    EventId = ev.EventId,
                    EventType = EdgeAuthInvalidationType.SessionRevoked,
                    AccountId = ev.AccountId.ToString("D"),
                    SessionId = ev.SessionId,
                    JwtId = ev.JwtId,
                    ExpiresUtc = EnsureUtc(ev.ExpiresUtc),
                    OccurredUtc = EnsureUtc(ev.OccurredUtc)
                }, publishNowUtc);
            }
            case nameof(AccountDisabledEvent):
            {
                AccountDisabledEvent? ev = JsonMode.FromJson<AccountDisabledEvent>(record.PayloadJson);
                if (ev == null)
                    return null;

                return RefreshOccurredUtc(new EdgeAuthInvalidationEvent
                {
                    EventId = ev.EventId,
                    EventType = EdgeAuthInvalidationType.AccountDisabled,
                    AccountId = ev.AccountId.ToString("D"),
                    IsDisabled = ev.IsDisabled,
                    OccurredUtc = EnsureUtc(ev.OccurredUtc)
                }, publishNowUtc);
            }
            case nameof(PermissionUpdatedEvent):
            {
                PermissionUpdatedEvent? ev = JsonMode.FromJson<PermissionUpdatedEvent>(record.PayloadJson);
                if (ev == null)
                    return null;

                return RefreshOccurredUtc(new EdgeAuthInvalidationEvent
                {
                    EventId = ev.EventId,
                    EventType = ev.IsCatalogBump
                        ? EdgeAuthInvalidationType.CatalogBumped
                        : EdgeAuthInvalidationType.PermissionUpdated,
                    AccountId = ev.AccountId?.ToString("D"),
                    PermissionVersion = ev.PermissionVersion,
                    CatalogVersion = ev.CatalogVersion,
                    PermissionOverrides = ev.PermissionOverrides,
                    IsFullAccountOverrideMap = ev.IsFullAccountOverrideMap,
                    OccurredUtc = EnsureUtc(ev.OccurredUtc)
                }, publishNowUtc);
            }
            default:
                return null;
        }
    }

    private static EdgeAuthInvalidationEvent RefreshOccurredUtc(
        EdgeAuthInvalidationEvent edgeEvent,
        DateTime publishNowUtc)
    {
        DateTime originalUtc = EnsureUtc(edgeEvent.OccurredUtc);
        DateTime effectiveUtc = publishNowUtc > originalUtc ? publishNowUtc : originalUtc;
        return edgeEvent with { OccurredUtc = effectiveUtc };
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();

    private static ExchangeDeclareState GetOrCreateDeclareState(IRabbitMqConnection connection)
    {
        return DeclareStates.GetValue(connection, static conn =>
        {
            var state = new ExchangeDeclareState();
            conn.ReconnectedAsync += () =>
            {
                Volatile.Write(ref state.Declared, 0);
                return Task.CompletedTask;
            };
            return state;
        });
    }

    private static async Task EnsureExchangeDeclaredAsync(
        IRabbitMqConnection connection,
        IChannel channel,
        CancellationToken cancellationToken)
    {
        ExchangeDeclareState state = GetOrCreateDeclareState(connection);
        if (Volatile.Read(ref state.Declared) == 1)
            return;

        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref state.Declared) == 1)
                return;

            await channel.ExchangeDeclareAsync(
                exchange: AccountShareConstants.EdgeAuthInvalidationExchange,
                type: ExchangeType.Fanout,
                durable: true,
                autoDelete: false,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref state.Declared, 1);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private static Task PublishRawJsonToFanoutAsync(
        IRabbitMqConnection connection,
        SagaOutboxRecord record,
        CancellationToken cancellationToken)
    {
        EdgeAuthInvalidationEvent? parsed = BuildEdgeEventFromOutboxRecord(record);
        if (parsed != null)
        {
            return PublishEventToFanoutAsync(connection, parsed, record, cancellationToken);
        }

        byte[] body = System.Text.Encoding.UTF8.GetBytes(
            string.IsNullOrWhiteSpace(record.PayloadJson) ? "{}" : record.PayloadJson);
        return PublishBytesToFanoutAsync(connection, body, record, cancellationToken);
    }

    private static Task PublishEventToFanoutAsync(
        IRabbitMqConnection connection,
        EdgeAuthInvalidationEvent edgeEvent,
        SagaOutboxRecord record,
        CancellationToken cancellationToken)
    {
        EdgeAuthInvalidationEvent stampedEvent = RefreshOccurredUtc(edgeEvent, DateTime.UtcNow);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(stampedEvent);
        return PublishBytesToFanoutAsync(connection, body, record, cancellationToken);
    }

    private static async Task PublishBytesToFanoutAsync(
        IRabbitMqConnection connection,
        byte[] body,
        SagaOutboxRecord record,
        CancellationToken cancellationToken)
    {
        IChannel? channel = await connection.RentPublishChannelAsync(cancellationToken).ConfigureAwait(false);
        if (channel == null || !channel.IsOpen)
        {
            if (channel != null)
            {
                await connection.ReturnPublishChannelAsync(channel).ConfigureAwait(false);
            }
            throw new InvalidOperationException("RabbitMQ publish channel unavailable for edge auth fanout.");
        }

        try
        {
            await EnsureExchangeDeclaredAsync(connection, channel, cancellationToken).ConfigureAwait(false);

            var props = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                MessageId = record.SagaId.ToString("D"),
                Type = nameof(EdgeAuthInvalidationEvent)
            };

            await channel.BasicPublishAsync(
                exchange: AccountShareConstants.EdgeAuthInvalidationExchange,
                routingKey: string.Empty,
                mandatory: false,
                basicProperties: props,
                body: body,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (DeclareStates.TryGetValue(connection, out ExchangeDeclareState? state))
            {
                Volatile.Write(ref state.Declared, 0);
            }
            throw;
        }
        finally
        {
            await connection.ReturnPublishChannelAsync(channel).ConfigureAwait(false);
        }
    }
}
