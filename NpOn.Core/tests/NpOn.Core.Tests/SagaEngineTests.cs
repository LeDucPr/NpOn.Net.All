using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;

namespace NpOn.Core.Tests;

[Collection("DriverGcBenchmarks")]
public class SagaEngineTests
{
    [Fact]
    public void SagaKeyHasher_Hash64_ShouldBeDeterministicAndHandleCompositeKeys()
    {
        const string compositeKey1 = "1001#5520#DEV_01";
        const string compositeKey2 = "1001#5520#DEV_02";

        long hash1A = SagaKeyHasher.Hash64(compositeKey1.AsSpan());
        long hash1B = SagaKeyHasher.Hash64(compositeKey1.AsSpan());
        long hash2 = SagaKeyHasher.Hash64(compositeKey2.AsSpan());

        Assert.NotEqual(0L, hash1A);
        Assert.Equal(hash1A, hash1B);
        Assert.NotEqual(hash1A, hash2);
    }

    [Fact]
    public void SagaKeyHasher_Hash64_LongKeyOver256Bytes_UsesArrayPool_MatchesByteSpan_WithZeroGcGen2()
    {
        string longAscii = new string('K', 512) + "#tenant_99";
        string longUtf8 = string.Concat(Enumerable.Repeat("bệnh_nhân_01#", 40));
        byte[] utf8Bytes = System.Text.Encoding.UTF8.GetBytes(longUtf8);
        Assert.True(System.Text.Encoding.UTF8.GetMaxByteCount(longUtf8.Length) > 256);

        long expectedLongUtf8Hash = SagaKeyHasher.Hash64(utf8Bytes.AsSpan());
        Assert.Equal(
            SagaKeyHasher.Hash64(System.Text.Encoding.UTF8.GetBytes(longAscii)),
            SagaKeyHasher.Hash64(longAscii.AsSpan()));
        Assert.Equal(expectedLongUtf8Hash, SagaKeyHasher.Hash64(longUtf8.AsSpan()));

        for (int i = 0; i < 200; i++)
            _ = SagaKeyHasher.Hash64(longUtf8.AsSpan());

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        int gen2Before = GC.CollectionCount(2);
        long lastHash = 0;
        for (int i = 0; i < 10_000; i++)
        {
            lastHash = SagaKeyHasher.Hash64(longUtf8.AsSpan());
            if (lastHash != expectedLongUtf8Hash)
                throw new InvalidOperationException($"Hash mismatch at iteration {i}");
        }
        int gen2Delta = GC.CollectionCount(2) - gen2Before;

        Assert.Equal(expectedLongUtf8Hash, lastHash);
        Assert.Equal(0, gen2Delta);
    }

    [Fact]
    public void SagaInboxEntityState_EvaluateTransition_ShouldEnforceStrictCausality()
    {
        var state = new SagaInboxEntityState
        {
            EntityType = ESagaEntityType.Account,
            KeyHash = 123456789L,
            LastAppliedVersion = 0
        };

        var genesisResult = state.EvaluateTransition(preVersion: 0, postVersion: 1);
        Assert.Equal(ESagaInboxProcessingResult.Applied, genesisResult);

        state.LastAppliedVersion = 1;

        var consecutiveResult = state.EvaluateTransition(preVersion: 1, postVersion: 2);
        Assert.Equal(ESagaInboxProcessingResult.Applied, consecutiveResult);

        state.LastAppliedVersion = 2;

        var staleResult = state.EvaluateTransition(preVersion: 0, postVersion: 1);
        Assert.Equal(ESagaInboxProcessingResult.DuplicateDropped, staleResult);

        var duplicateResult = state.EvaluateTransition(preVersion: 1, postVersion: 2);
        Assert.Equal(ESagaInboxProcessingResult.DuplicateDropped, duplicateResult);

        var gapResult = state.EvaluateTransition(preVersion: 4, postVersion: 5);
        Assert.Equal(ESagaInboxProcessingResult.DeferredOutOfOrder, gapResult);
    }

    [Fact]
    public void SagaMergeFusionEngine_FuseSingle_ShouldCorrectlyClassifyInsertAndDeltaUpdate()
    {
        var insertAudit = SagaMergeFusionEngine.FuseSingle(
            ESagaEntityType.Account,
            compositeKey: "ACC_999",
            isInsert: true,
            currentVersion: 1,
            deltaJson: null,
            actorId: "agent_admin");

        Assert.Equal(EMergeClassification.Inserted, insertAudit.OperationType);
        Assert.Equal(0, insertAudit.FromVersion);
        Assert.Equal(1, insertAudit.ToVersion);
        Assert.False(insertAudit.IsNoOp);

        const string deltaJson = "{\"phone_number\":{\"old\":\"0901\",\"new\":\"0909\"}}";
        var updateAudit = SagaMergeFusionEngine.FuseSingle(
            ESagaEntityType.Account,
            compositeKey: "ACC_999",
            isInsert: false,
            currentVersion: 2,
            deltaJson: deltaJson,
            actorId: "agent_admin");

        Assert.Equal(EMergeClassification.Updated, updateAudit.OperationType);
        Assert.Equal(1, updateAudit.FromVersion);
        Assert.Equal(2, updateAudit.ToVersion);
        Assert.Equal(deltaJson, updateAudit.ChangedFieldsJson);
        Assert.False(updateAudit.IsNoOp);

        var noOpAudit = SagaMergeFusionEngine.FuseSingle(
            ESagaEntityType.Account,
            compositeKey: "ACC_999",
            isInsert: false,
            currentVersion: 2,
            deltaJson: null,
            actorId: "agent_admin");

        Assert.Equal(EMergeClassification.NoOp, noOpAudit.OperationType);
        Assert.True(noOpAudit.IsNoOp);
    }

    [Fact]
    public void SagaAuditChannel_NonBlockingPush_ShouldHandleHighThroughput()
    {
        using var channel = new SagaAuditChannel(capacity: 50000);
        const int batchCount = 1000;
        const int auditsPerBatch = 5;

        var pushSw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < batchCount; i++)
        {
            var audits = new List<SagaEntityAudit>(auditsPerBatch);
            for (int j = 0; j < auditsPerBatch; j++)
            {
                audits.Add(new SagaEntityAudit
                {
                    EntityType = ESagaEntityType.Device,
                    KeyHash = i * 10 + j,
                    OperationType = EMergeClassification.Inserted,
                    FromVersion = 0,
                    ToVersion = 1
                });
            }
            bool written = channel.TryWrite(new SagaAuditBatch(audits));
            Assert.True(written);
        }
        pushSw.Stop();

        Assert.True(pushSw.ElapsedMilliseconds < 500, $"Push duration {pushSw.ElapsedMilliseconds} ms too slow");

        int readBatches = 0;
        while (channel.Reader.TryRead(out var batch))
        {
            Assert.Equal(auditsPerBatch, batch.Audits.Count);
            readBatches++;
        }

        Assert.Equal(batchCount, readBatches);
    }

    [Fact]
    public void SagaConcurrencyConflictException_ShouldCarryMetadata()
    {
        var ex = new SagaConcurrencyConflictException(ESagaEntityType.Account, "ACC_123", expectedVersion: 5);

        Assert.Equal(ESagaEntityType.Account, ex.EntityType);
        Assert.Equal("ACC_123", ex.EntityKey);
        Assert.Equal(5, ex.ExpectedVersion);
        Assert.Contains("OCC Conflict", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IndexerMode_GuidGenerators_ShouldGenerateAccurateVersionsAndFormats()
    {
        var v7A = IndexerMode.CreateGuid();
        var v7B = IndexerMode.CreateGuidV7();
        var sagaId = IndexerMode.CreateSagaId();
        var auditId = IndexerMode.CreateAuditId();

        Assert.Equal(7, v7A.Version);
        Assert.Equal(7, v7B.Version);
        Assert.Equal(7, sagaId.Version);
        Assert.Equal(7, auditId.Version);

        var v4 = IndexerMode.CreateGuidV4();
        Assert.Equal(4, v4.Version);

        var shortGuid = IndexerMode.CreateShortGuid();
        Assert.Equal(22, shortGuid.Length);
        Assert.DoesNotContain("+", shortGuid);
        Assert.DoesNotContain("/", shortGuid);

        var comb = IndexerMode.CreateCombGuid();
        Assert.NotEqual(Guid.Empty, comb);
    }
}
