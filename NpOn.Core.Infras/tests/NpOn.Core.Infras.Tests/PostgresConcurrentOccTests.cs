using System.Collections.Concurrent;
using Common.Extensions.NpOn.BaseDbFactory.Saga;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using NpOn.Core.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace NpOn.Core.Tests;

[Collection("PostgresAndRabbitMqSagaSerial")]
public sealed class PostgresConcurrentOccTests(ITestOutputHelper output)
{
    private static string PostgresConnStr => LiveTestEndpoints.PostgresVerifyConnStr;

    [TableLoader("saga_t5_pg_concurrent_occ")]
    [Saga(AutoOcc = true, EmitOutboxByDefault = true, EmitAuditByDefault = false)]
    [SagaOutbox("pg.occ")]
    public sealed record PgConcurrentOccEntity : BaseDomain
    {
        [Field("id")]
        [Pk("id")]
        public Guid Id { get; set; }

        [Field("version_id")]
        [SagaVersion("version_id")]
        public long VersionId { get; set; }

        [Field("balance")]
        [SagaMergeRule(ESagaMergeRule.IncrementOnUpdate)]
        public long Balance { get; set; }

        [Field("label")]
        [SagaMergeRule(ESagaMergeRule.Overwrite)]
        public string? Label { get; set; }
    }

    private static async Task<PostgresFactoryWrapper> PrepareTableAsync()
    {
        await LiveTestEndpoints.EnsurePostgresV001SchemaAsync(PostgresConnStr);
        var pg = new PostgresFactoryWrapper(PostgresConnStr, new ObjectPoolStore(), connectionNumber: 16, isUseCaching: false);
        await pg.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS public.saga_t5_pg_concurrent_occ (
                id UUID PRIMARY KEY,
                version_id BIGINT NOT NULL,
                balance BIGINT NOT NULL,
                label VARCHAR(128) NULL
            );
            TRUNCATE TABLE public.saga_t5_pg_concurrent_occ;
            DELETE FROM public.saga_outbox WHERE entity_type = 'saga_t5_pg_concurrent_occ';
            """, []);
        return pg;
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task ConcurrentUpdate_ViaSagaTransactionBuilder_WithoutWithLock_ShouldYield1WinnerAndNMinus1Conflicts()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output)) return;

        var pg = await PrepareTableAsync();
        var id = Guid.NewGuid();
        var seed = new PgConcurrentOccEntity { Id = id, VersionId = 1, Balance = 100, Label = "init" };
        await pg.WithSaga().WithoutOutbox().MergeWithDeltaAudit([seed]).CommitOrThrowAsync();

        const int workers = 8;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int winners = 0;
        var conflicts = new ConcurrentBag<SagaConcurrencyConflictException>();
        var unexpected = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, workers).Select(async i =>
        {
            await gate.Task.ConfigureAwait(false);
            try
            {
                var res = await pg.WithSaga()
                    .TrackVersion<PgConcurrentOccEntity>(id, 1)
                    .MergeWithDeltaAudit([seed with { VersionId = 1, Balance = 10, Label = $"w{i}" }])
                    .CommitOrThrowAsync()
                    .ConfigureAwait(false);
                if (res.UpdatedCount == 1)
                    Interlocked.Increment(ref winners);
            }
            catch (SagaConcurrencyConflictException occEx)
            {
                conflicts.Add(occEx);
            }
            catch (Exception ex)
            {
                unexpected.Add(ex);
            }
        }).ToArray();

        gate.SetResult();
        await Task.WhenAll(tasks);

        Assert.Empty(unexpected);
        Assert.Equal(1, winners);
        Assert.Equal(workers - 1, conflicts.Count);
        Assert.Equal(2L, await pg.ReadVersionAsync("public.saga_t5_pg_concurrent_occ", "id", id, "version_id"));

        using var balRes = await pg.ExecuteAsync($"SELECT balance FROM public.saga_t5_pg_concurrent_occ WHERE id = '{id:D}';", []);
        Assert.Equal(110L, Convert.ToInt64(((INpOnTableWrapper)balRes!).RawData![0][0]));

        using var outboxRes = await pg.ExecuteAsync(
            $"SELECT COUNT(*) FROM public.saga_outbox WHERE entity_type = 'saga_t5_pg_concurrent_occ' AND entity_key = '{id:D}';", []);
        Assert.Equal(1L, Convert.ToInt64(((INpOnTableWrapper)outboxRes!).RawData![0][0]));

        var staleResp = new TestOperationResponse();
        var commitResult = await pg.WithSaga()
            .TrackVersion<PgConcurrentOccEntity>(id, 1)
            .MergeWithDeltaAudit([seed with { VersionId = 1, Balance = 10 }])
            .CommitAsync(staleResp);
        Assert.False(commitResult.Succeeded);
        Assert.Equal(EErrorCode.ConcurrencyConflict, staleResp.ErrorCode);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(0L)]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task ConcurrentInsertAndUpdate_ViaISagaDbAdapter_WithoutWithLock_ShouldYield1WinnerAndNMinus1Conflicts(long initialVersion)
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output)) return;

        var pg = await PrepareTableAsync();
        ISagaDbAdapter adapter = pg;

        var cols = new List<SagaMergeColumnSpec>
        {
            new("id", typeof(Guid), true, false, false, ESagaMaskMode.None, ESagaMergeRule.Overwrite),
            new("version_id", typeof(long), false, true, false, ESagaMaskMode.None, ESagaMergeRule.Overwrite),
            new("balance", typeof(long), false, false, false, ESagaMaskMode.None, ESagaMergeRule.IncrementOnUpdate),
            new("label", typeof(string), false, false, false, ESagaMaskMode.None, ESagaMergeRule.Overwrite)
        };

        var insertId = Guid.NewGuid();
        const int workers = 6;

        // Pre-warm pooled connections so all workers hit PostgreSQL simultaneously rather than
        // serializing behind cold Npgsql TCP handshakes.
        await Task.WhenAll(Enumerable.Range(0, workers).Select(async _ =>
        {
            using var warm = await pg.ExecuteAsync("SELECT 1;", []).ConfigureAwait(false);
        }));

        var insGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int insWinners = 0;
        int insLateUpdates = 0;
        var insConflicts = new ConcurrentBag<SagaAdapterConflictException>();
        var insUnexpected = new ConcurrentBag<Exception>();

        var insTasks = Enumerable.Range(0, workers).Select(async i =>
        {
            var req = new SagaMergeExecutionRequest
            {
                TableName = "saga_t5_pg_concurrent_occ",
                QualifiedTableName = "public.saga_t5_pg_concurrent_occ",
                PrimaryKeyColumn = "id",
                VersionColumn = "version_id",
                HasNumericVersion = true,
                UseOcc = true,
                EmitOutbox = true,
                IsUseDefaultWhenNull = true,
                OutboxEventPrefix = "pg.occ",
                LockKeys = [],
                Columns = cols,
                Entities =
                [
                    new SagaMergeEntityRequest(
                        insertId.ToString("D"),
                        SagaAdapterHelpers.Hash64(insertId.ToString("D").AsSpan()),
                        Guid.CreateVersion7(),
                        insertId,
                        initialVersion,
                        [insertId, initialVersion, 100L, $"ins_{i}"])
                ]
            };

            await insGate.Task.ConfigureAwait(false);
            try
            {
                var r = await adapter.ExecuteSagaMergeAsync(req).ConfigureAwait(false);
                if (r.InsertedCount == 1)
                    Interlocked.Increment(ref insWinners);
                else if (r.UpdatedCount == 1)
                    Interlocked.Increment(ref insLateUpdates);
            }
            catch (SagaAdapterConflictException ex)
            {
                insConflicts.Add(ex);
            }
            catch (Exception ex)
            {
                insUnexpected.Add(ex);
            }
        }).ToArray();

        insGate.SetResult();
        await Task.WhenAll(insTasks);

        Assert.Empty(insUnexpected);
        Assert.Equal(1, insWinners);
        if (initialVersion == 0L)
        {
            // Genesis ExpectedVersion=0 can never match a committed v1 row, even if a worker is preempted.
            Assert.Equal(0, insLateUpdates);
            Assert.Equal(workers - 1, insConflicts.Count);
        }
        else
        {
            // When initialVersion=1, a worker preempted strictly past v1 commit legally matches
            // target.version_id=1 and performs at most one OCC-protected v1->v2 update; all remaining workers conflict.
            Assert.InRange(insLateUpdates, 0, 1);
            Assert.Equal(workers - 1 - insLateUpdates, insConflicts.Count);
        }

        long versionAfterInsertPhase = 1L + insLateUpdates;
        Assert.Equal(versionAfterInsertPhase, await pg.ReadVersionAsync("public.saga_t5_pg_concurrent_occ", "id", insertId, "version_id"));

        using (var outboxRes = await pg.ExecuteAsync(
            $"SELECT COUNT(*) FROM public.saga_outbox WHERE entity_type = 'saga_t5_pg_concurrent_occ' AND entity_key = '{insertId:D}';", []))
        {
            Assert.Equal(versionAfterInsertPhase, Convert.ToInt64(((INpOnTableWrapper)outboxRes!).RawData![0][0]));
        }

        var updGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int updWinners = 0;
        var updConflicts = new ConcurrentBag<SagaAdapterConflictException>();
        var updUnexpected = new ConcurrentBag<Exception>();

        var updTasks = Enumerable.Range(0, workers).Select(async i =>
        {
            var req = new SagaMergeExecutionRequest
            {
                TableName = "saga_t5_pg_concurrent_occ",
                QualifiedTableName = "public.saga_t5_pg_concurrent_occ",
                PrimaryKeyColumn = "id",
                VersionColumn = "version_id",
                HasNumericVersion = true,
                UseOcc = true,
                EmitOutbox = true,
                IsUseDefaultWhenNull = true,
                OutboxEventPrefix = "pg.occ",
                LockKeys = [],
                Columns = cols,
                Entities =
                [
                    new SagaMergeEntityRequest(
                        insertId.ToString("D"),
                        SagaAdapterHelpers.Hash64(insertId.ToString("D").AsSpan()),
                        Guid.CreateVersion7(),
                        insertId,
                        versionAfterInsertPhase,
                        [insertId, versionAfterInsertPhase, 50L, $"upd_{i}"])
                ]
            };

            await updGate.Task.ConfigureAwait(false);
            try
            {
                var r = await adapter.ExecuteSagaMergeAsync(req).ConfigureAwait(false);
                if (r.UpdatedCount == 1)
                    Interlocked.Increment(ref updWinners);
            }
            catch (SagaAdapterConflictException ex)
            {
                updConflicts.Add(ex);
            }
            catch (Exception ex)
            {
                updUnexpected.Add(ex);
            }
        }).ToArray();

        updGate.SetResult();
        await Task.WhenAll(updTasks);

        Assert.Empty(updUnexpected);
        Assert.Equal(1, updWinners);
        Assert.Equal(workers - 1, updConflicts.Count);
        Assert.Equal(versionAfterInsertPhase + 1L, await pg.ReadVersionAsync("public.saga_t5_pg_concurrent_occ", "id", insertId, "version_id"));

        using (var outboxRes2 = await pg.ExecuteAsync(
            $"SELECT COUNT(*) FROM public.saga_outbox WHERE entity_type = 'saga_t5_pg_concurrent_occ' AND entity_key = '{insertId:D}';", []))
        {
            Assert.Equal(versionAfterInsertPhase + 1L, Convert.ToInt64(((INpOnTableWrapper)outboxRes2!).RawData![0][0]));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task MultiRowBatchOcc_WithoutWithLock_And_NoOp_ShouldAttributeExactCulprit_And_RollbackWholeBatch()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output)) return;

        var pg = await PrepareTableAsync();
        var id0 = Guid.NewGuid();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();

        var e0 = new PgConcurrentOccEntity { Id = id0, VersionId = 1, Balance = 100, Label = "r0" };
        var e1 = new PgConcurrentOccEntity { Id = id1, VersionId = 1, Balance = 200, Label = "r1" };
        var e2 = new PgConcurrentOccEntity { Id = id2, VersionId = 1, Balance = 300, Label = "r2" };
        await pg.WithSaga().WithoutOutbox().MergeWithDeltaAudit([e0, e1, e2]).CommitOrThrowAsync();

        await pg.WithSaga()
            .WithoutOutbox()
            .TrackVersion<PgConcurrentOccEntity>(id1, 1)
            .MergeWithDeltaAudit([e1 with { VersionId = 1, Balance = 25 }])
            .CommitOrThrowAsync();

        var ex = await Assert.ThrowsAsync<SagaConcurrencyConflictException>(() =>
            pg.WithSaga()
                .TrackVersion<PgConcurrentOccEntity>(id0, 1)
                .TrackVersion<PgConcurrentOccEntity>(id1, 1)
                .TrackVersion<PgConcurrentOccEntity>(id2, 1)
                .MergeWithDeltaAudit([
                    e0 with { VersionId = 1, Balance = 10, Label = "r0_new" },
                    e1 with { VersionId = 1, Balance = 10, Label = "r1_stale" },
                    e2 with { VersionId = 1, Balance = 10, Label = "r2_new" }
                ])
                .CommitOrThrowAsync());

        Assert.Equal(id1.ToString("D"), ex.EntityKey);
        Assert.Equal(1L, ex.ExpectedVersion);
        Assert.Equal(2L, ex.ActualVersion);

        Assert.Equal(1L, await pg.ReadVersionAsync("public.saga_t5_pg_concurrent_occ", "id", id0, "version_id"));
        Assert.Equal(2L, await pg.ReadVersionAsync("public.saga_t5_pg_concurrent_occ", "id", id1, "version_id"));
        Assert.Equal(1L, await pg.ReadVersionAsync("public.saga_t5_pg_concurrent_occ", "id", id2, "version_id"));

        using var outboxRes = await pg.ExecuteAsync(
            "SELECT COUNT(*) FROM public.saga_outbox WHERE entity_type = 'saga_t5_pg_concurrent_occ';", []);
        Assert.Equal(0L, Convert.ToInt64(((INpOnTableWrapper)outboxRes!).RawData![0][0]));

        var noOpRes = await pg.WithSaga()
            .TrackVersion<PgConcurrentOccEntity>(id0, 1)
            .MergeWithDeltaAudit([e0 with { Balance = 0 }])
            .CommitOrThrowAsync();
        Assert.Equal(1, noOpRes.NoOpCount);
        Assert.Equal(0, noOpRes.OutboxInsertedCount);
        Assert.Equal(1L, await pg.ReadVersionAsync("public.saga_t5_pg_concurrent_occ", "id", id0, "version_id"));
    }
}
