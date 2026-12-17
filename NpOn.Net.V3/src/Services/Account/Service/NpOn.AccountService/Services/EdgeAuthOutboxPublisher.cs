using System.Text.Json;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using NpOn.Security.Jwt;
using RabbitMQ.Client;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

/// <summary>
/// Publishes cross-service invalidation outbox records to the RabbitMQ fanout exchange
/// <c>npon.edge.auth.invalidation</c> consumed by <c>NpOn.SSO</c> Edge gateways.
/// </summary>
public static class EdgeAuthOutboxPublisher
{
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
                SessionRevokedEvent? ev = JsonMode.FromJson<SessionRevokedEvent>(record.PayloadJson);
                if (ev == null)
                {
                    return Task.CompletedTask;
                }

                var edgeEvent = new EdgeAuthInvalidationEvent
                {
                    EventId = ev.EventId,
                    EventType = EdgeAuthInvalidationType.SessionRevoked,
                    AccountId = ev.AccountId.ToString("D"),
                    SessionId = ev.SessionId,
                    JwtId = ev.JwtId,
                    ExpiresUtc = DateTime.SpecifyKind(ev.ExpiresUtc, DateTimeKind.Utc),
                    OccurredUtc = DateTime.SpecifyKind(ev.OccurredUtc, DateTimeKind.Utc)
                };

                return PublishEventToFanoutAsync(rabbitMqConnection, edgeEvent, record, ct);
            });

        options.RegisterCustomPublisher(
            nameof(AccountDisabledEvent),
            (record, _, ct) =>
            {
                AccountDisabledEvent? ev = JsonMode.FromJson<AccountDisabledEvent>(record.PayloadJson);
                if (ev == null)
                {
                    return Task.CompletedTask;
                }

                var edgeEvent = new EdgeAuthInvalidationEvent
                {
                    EventId = ev.EventId,
                    EventType = EdgeAuthInvalidationType.AccountDisabled,
                    AccountId = ev.AccountId.ToString("D"),
                    IsDisabled = ev.IsDisabled,
                    OccurredUtc = DateTime.SpecifyKind(ev.OccurredUtc, DateTimeKind.Utc)
                };

                return PublishEventToFanoutAsync(rabbitMqConnection, edgeEvent, record, ct);
            });

        options.RegisterCustomPublisher(
            nameof(PermissionUpdatedEvent),
            (record, _, ct) =>
            {
                PermissionUpdatedEvent? ev = JsonMode.FromJson<PermissionUpdatedEvent>(record.PayloadJson);
                if (ev == null)
                {
                    return Task.CompletedTask;
                }

                var edgeEvent = new EdgeAuthInvalidationEvent
                {
                    EventId = ev.EventId,
                    EventType = ev.IsCatalogBump
                        ? EdgeAuthInvalidationType.CatalogBumped
                        : EdgeAuthInvalidationType.PermissionUpdated,
                    AccountId = ev.AccountId?.ToString("D"),
                    PermissionVersion = ev.PermissionVersion,
                    CatalogVersion = ev.CatalogVersion,
                    PermissionOverrides = ev.PermissionOverrides,
                    OccurredUtc = DateTime.SpecifyKind(ev.OccurredUtc, DateTimeKind.Utc)
                };

                return PublishEventToFanoutAsync(rabbitMqConnection, edgeEvent, record, ct);
            });
    }

    private static Task PublishRawJsonToFanoutAsync(
        IRabbitMqConnection connection,
        SagaOutboxRecord record,
        CancellationToken cancellationToken)
    {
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
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(edgeEvent);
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
            await channel.ExchangeDeclareAsync(
                exchange: AccountShareConstants.EdgeAuthInvalidationExchange,
                type: ExchangeType.Fanout,
                durable: true,
                autoDelete: false,
                arguments: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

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
        finally
        {
            await connection.ReturnPublishChannelAsync(channel).ConfigureAwait(false);
        }
    }
}
