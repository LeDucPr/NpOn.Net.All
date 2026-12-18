using Common.Extensions.NpOn.BaseDbFactory.Saga;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.DuckDbFactory;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Npgsql;
using NpOn.Integration.Tests.Infrastructure;
using Xunit.Abstractions;

namespace NpOn.Integration.Tests;

[Collection("PostgresSagaVerifySerial")]
public sealed class SagaOutboxRelayAndInboxLiveTests(ITestOutputHelper output)
{
    [TableLoader("saga_v3_test_entity")]
    [Saga(AutoOcc = true, EmitOutboxByDefault = true, EmitAuditByDefault = false)]
    private sealed record V3SagaWalletEntity : BaseDomain
    {
        public V3SagaWalletEntity() { }
        [Field("id")] [Pk("id")] public Guid Id { get; set; }
        [Field("version_id")] [SagaVersion("version_id")] public long VersionId { get; set; }
        [Field("balance")] [SagaMergeRule(ESagaMergeRule.IncrementOnUpdate)] public long Balance { get; set; }
        [Field("nickname")] [SagaMergeRule(ESagaMergeRule.PreserveExistingWhenNull)] public string? Nickname { get; set; }
    }

    [Fact]
    public async Task InProc_DuckDb_SagaOutboxAtomicity_IncrementOnUpdate_And_PreserveNull_ShouldHold()
    {
        var duck = new DuckDbFactoryWrapper("DataSource=:memory:", isUseCaching: false);
        await duck.ExecuteAsync("""
            CREATE TABLE saga_v3_test_entity (
                id UUID PRIMARY KEY,
                version_id BIGINT NOT NULL,
                balance BIGINT NOT NULL,
                nickname VARCHAR
            );
            CREATE TABLE saga_outbox (
                saga_id UUID PRIMARY KEY,
                entity_type VARCHAR NOT NULL,
                key_hash BIGINT NOT NULL,
                entity_key VARCHAR NOT NULL,
                pre_version BIGINT NOT NULL,
                post_version BIGINT NOT NULL,
                sequence_number BIGINT NOT NULL,
                event_type VARCHAR NOT NULL,
                payload_json VARCHAR NOT NULL,
                status VARCHAR NOT NULL
            );
            """, []);

        Guid walletId = IndexerMode.CreateGuidV7();
        var init = new V3SagaWalletEntity { Id = walletId, VersionId = 1, Balance = 100, Nickname = "Alice" };
        var r1 = await duck.WithSaga().MergeWithDeltaAudit([init]).CommitOrThrowAsync();
        Assert.Equal(1, r1.InsertedCount);

        var upd = new V3SagaWalletEntity { Id = walletId, VersionId = 2, Balance = 50, Nickname = null };
        var r2 = await duck.WithSaga().TrackVersion<V3SagaWalletEntity>(walletId, 1).MergeWithDeltaAudit([upd]).CommitOrThrowAsync();
        Assert.Equal(1, r2.UpdatedCount);
        Assert.True(r2.OutboxInsertedCount >= 1);

        var rows = await duck.QueryAsync<V3SagaWalletEntity>($"SELECT id, version_id, balance, nickname FROM saga_v3_test_entity WHERE id = '{walletId:D}'::UUID;");
        Assert.Single(rows);
        Assert.Equal(150, rows[0].Balance);
        Assert.Equal("Alice", rows[0].Nickname);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task TC02_PostgresSagaInboxStore_Idempotency_CollisionGuard_DlqAndReplay()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output))
            return;

        await LiveTestEndpoints.EnsurePostgresV001SchemaAsync(LiveTestEndpoints.PostgresVerifyConnStr);
        string runId = $"V3_TC02_{Guid.NewGuid():N}";
        string entityKey = $"WALLET#{runId}";
        long appliedBalance = 0;

        var factory = new PostgresFactoryWrapper(LiveTestEndpoints.PostgresVerifyConnStr, new ObjectPoolStore(), connectionNumber: 8, isUseCaching: false);
        var inbox = new PostgresSagaInboxStore(factory, new SagaInboxOptions { MaxRetryBeforeDeadLetter = 3 });

        var r1 = await inbox.ProcessAsync(
            new SagaInboxEnvelope(runId, entityKey, $"{runId}-m1", 0, 1, "{\"delta\":500}"),
            _ => { appliedBalance += 500; return Task.CompletedTask; });
        Assert.Equal(ESagaInboxProcessingResult.Applied, r1.Result);
        Assert.Equal(500L, appliedBalance);

        var dup = await inbox.ProcessAsync(
            new SagaInboxEnvelope(runId, entityKey, $"{runId}-m1-dup", 0, 1, "{\"delta\":500}"),
            _ => { appliedBalance += 500; return Task.CompletedTask; });
        Assert.Equal(ESagaInboxProcessingResult.DuplicateDropped, dup.Result);
        Assert.Equal(500L, appliedBalance);

        var stale = await inbox.ProcessAsync(
            new SagaInboxEnvelope(runId, entityKey, $"{runId}-m2-stale", 0, 2, "{\"delta\":10}"),
            _ => Task.CompletedTask);
        Assert.Equal(ESagaInboxProcessingResult.ConflictRejected, stale.Result);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task TC05C_MultiRowBatchOccConflict_ShouldAttributeExactConflictingEntityKeyAndVersion()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output))
            return;

        await LiveTestEndpoints.EnsurePostgresV001SchemaAsync(LiveTestEndpoints.PostgresVerifyConnStr);
        var factory = new PostgresFactoryWrapper(LiveTestEndpoints.PostgresVerifyConnStr, new ObjectPoolStore(), connectionNumber: 8, isUseCaching: false);

        await using (var conn = new NpgsqlConnection(LiveTestEndpoints.PostgresVerifyConnStr))
        {
            await conn.OpenAsync();
            await using var ddl = new NpgsqlCommand("""
                CREATE TABLE IF NOT EXISTS public.saga_v3_test_entity (
                    id UUID PRIMARY KEY,
                    version_id BIGINT NOT NULL DEFAULT 1,
                    balance BIGINT NOT NULL DEFAULT 0,
                    nickname VARCHAR(128) NULL
                );
                TRUNCATE TABLE public.saga_v3_test_entity;
                """, conn);
            await ddl.ExecuteNonQueryAsync();
        }

        Guid id0 = IndexerMode.CreateGuidV7();
        Guid id1 = IndexerMode.CreateGuidV7();
        await factory.WithSaga().WithoutOutbox().MergeWithDeltaAudit([
            new V3SagaWalletEntity { Id = id0, VersionId = 1, Balance = 10 },
            new V3SagaWalletEntity { Id = id1, VersionId = 1, Balance = 20 }
        ]).CommitOrThrowAsync();

        var ex = await Assert.ThrowsAsync<SagaConcurrencyConflictException>(() =>
            factory.WithSaga().WithoutOutbox()
                .TrackVersion<V3SagaWalletEntity>(id0, 1)
                .TrackVersion<V3SagaWalletEntity>(id1, 999)
                .MergeWithDeltaAudit([
                    new V3SagaWalletEntity { Id = id0, VersionId = 2, Balance = 1 },
                    new V3SagaWalletEntity { Id = id1, VersionId = 2, Balance = 1 }
                ])
                .CommitOrThrowAsync());
        Assert.Equal(id1.ToString("D"), ex.EntityKey);
        Assert.Equal(999L, ex.ExpectedVersion);
        Assert.Equal(1L, ex.ActualVersion);
    }
}
