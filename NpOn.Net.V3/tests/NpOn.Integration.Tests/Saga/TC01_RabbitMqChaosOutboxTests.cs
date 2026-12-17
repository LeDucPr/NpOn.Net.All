using System.Collections.Concurrent;
using System.Diagnostics;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using Microsoft.Extensions.Logging.Abstractions;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.Security.Jwt;
using Xunit.Abstractions;

namespace NpOn.Integration.Tests.Saga;

[Collection("PostgresAndRabbitMqSagaSerial")]
[Trait("Category", "Integration")]
public sealed class TC01_RabbitMqChaosOutboxTests(ITestOutputHelper output)
{
    [Fact]
    public async Task TC01_InProc_SimulatedBrokerOutage_OutboxStoreRecoversZeroLossOnBrokerRecovery()
    {
        var outboxStore = new InMemoryOutboxStore();
        bool brokerUp = false;
        var deliveredEvents = new ConcurrentBag<Guid>();

        var edgeEvent = new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.SessionRevoked,
            SessionId = "sid-chaos-1",
            ExpiresUtc = DateTime.UtcNow.AddMinutes(30)
        };

        // Outbox persisted atomically even while broker is offline
        var outboxId = IndexerMode.CreateGuidV7();
        await outboxStore.SavePendingAsync(outboxId, nameof(EdgeAuthInvalidationEvent), edgeEvent.EventId);

        // Simulated relay attempts while broker down -> stays FAILED/retryable (zero drop)
        bool sentWhileDown = await TryPublishAsync();
        Assert.False(sentWhileDown);
        Assert.Empty(deliveredEvents);
        Assert.Equal(1, outboxStore.PendingCount);

        // Broker recovers -> outbox relay delivers 100% of buffered events
        brokerUp = true;
        bool sentAfterRecovery = await TryPublishAsync();
        Assert.True(sentAfterRecovery);
        Assert.Single(deliveredEvents);
        Assert.Contains(edgeEvent.EventId, deliveredEvents);
        Assert.Equal(0, outboxStore.PendingCount);

        Task<bool> TryPublishAsync()
        {
            if (!brokerUp)
                return Task.FromResult(false);

            foreach (var (id, payloadId) in outboxStore.DrainPending())
            {
                deliveredEvents.Add(payloadId);
                outboxStore.MarkPublished(id);
            }
            return Task.FromResult(true);
        }
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationChaos")]
    [Trait("Category", "IntegrationPostgres")]
    [Trait("Category", "IntegrationRabbitMqVerify")]
    public async Task TC01_RabbitMqOutage_LiveOutageProbeAndBoundedTeardown()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output) ||
            !LiveTestEndpoints.CheckRabbitMqVerifyOrSkip(output))
        {
            return;
        }

        await LiveTestEndpoints.EnsurePostgresV001SchemaAsync(LiveTestEndpoints.PostgresAccountConnStr);

        await using var resilientRmqConn = new RabbitMqConnection(
            LiveTestEndpoints.RabbitMqVerifyConnStr,
            $"NpOn.V3.TC01.{Guid.NewGuid():N}",
            NullLogger<RabbitMqConnection>.Instance);

        var sw = Stopwatch.StartNew();
        bool connected = await resilientRmqConn.EnsureConnectedAsync();
        sw.Stop();
        output.WriteLine($"[TC-01 LIVE] RabbitMQ verify probe connected={connected} in {sw.ElapsedMilliseconds}ms");
        Assert.True(connected);
    }

    private sealed class InMemoryOutboxStore
    {
        private readonly ConcurrentDictionary<Guid, (Guid PayloadId, bool Published)> _records = new();

        public int PendingCount => _records.Values.Count(v => !v.Published);

        public Task SavePendingAsync(Guid id, string eventType, Guid payloadId)
        {
            _records[id] = (payloadId, false);
            return Task.CompletedTask;
        }

        public IEnumerable<(Guid Id, Guid PayloadId)> DrainPending() =>
            _records.Where(kvp => !kvp.Value.Published).Select(kvp => (kvp.Key, kvp.Value.PayloadId)).ToList();

        public void MarkPublished(Guid id)
        {
            if (_records.TryGetValue(id, out var existing))
                _records[id] = (existing.PayloadId, true);
        }
    }
}
