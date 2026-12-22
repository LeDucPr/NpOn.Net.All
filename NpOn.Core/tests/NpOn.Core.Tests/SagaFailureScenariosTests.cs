using System.Threading.Channels;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.Saga;
using Common.Extensions.NpOn.Saga.Inbox;
using Common.Extensions.NpOn.Saga.Ports;

namespace NpOn.Core.Tests;

public class SagaFailureScenariosTests
{
    #region 1. Queue & Channel Failures (SagaAuditChannel)

    [Fact]
    public void Channel_BoundedCapacity_WhenBufferFull_TryWriteShouldReturnFalseAsBackpressure()
    {
        using var channel = new SagaAuditChannel(capacity: 2, BoundedChannelFullMode.Wait);
        var batch1 = new SagaAuditBatch(new List<SagaEntityAudit>());
        var batch2 = new SagaAuditBatch(new List<SagaEntityAudit>());
        var batch3 = new SagaAuditBatch(new List<SagaEntityAudit>());

        Assert.True(channel.TryWrite(batch1), "1st write must succeed");
        Assert.True(channel.TryWrite(batch2), "2nd write must succeed");
        Assert.Equal(2, channel.Count);

        bool write3 = channel.TryWrite(batch3);
        Assert.False(write3, "3rd write must return false when bounded buffer is saturated");
        Assert.Equal(2, channel.Count);

        Assert.True(channel.Reader.TryRead(out var readItem));
        Assert.NotNull(readItem);
        Assert.Equal(1, channel.Count);

        Assert.True(channel.TryWrite(batch3), "Write must succeed once buffer has space freed");
        Assert.Equal(2, channel.Count);
    }

    [Fact]
    public async Task Channel_Completed_WhenClosed_TryWriteShouldReturnFalse_AndWriteAsyncShouldThrowChannelClosedException()
    {
        using var channel = new SagaAuditChannel(capacity: 5);
        var batch = new SagaAuditBatch(new List<SagaEntityAudit>());

        channel.Complete();

        bool writeResult = channel.TryWrite(batch);
        Assert.False(writeResult, "TryWrite on completed/closed channel must return false");

        await Assert.ThrowsAsync<ChannelClosedException>(async () =>
        {
            await channel.WriteAsync(batch);
        });
    }

    [Fact]
    public async Task Channel_WriteAsync_WhenBufferFullAndCancelled_ShouldThrowOperationCanceledException()
    {
        using var channel = new SagaAuditChannel(capacity: 1);
        var batch1 = new SagaAuditBatch(new List<SagaEntityAudit>());
        var batch2 = new SagaAuditBatch(new List<SagaEntityAudit>());

        Assert.True(channel.TryWrite(batch1));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await channel.WriteAsync(batch2, cts.Token);
        });
    }

    [Fact]
    public void Channel_EmptyReader_TryRead_ShouldReturnFalseCleanlyWithoutBlocking()
    {
        using var channel = new SagaAuditChannel(capacity: 10);

        Assert.Equal(0, channel.Count);
        bool readSuccess = channel.Reader.TryRead(out var batch);

        Assert.False(readSuccess);
        Assert.Null(batch);
    }

    [Fact]
    public void Channel_Disposal_DoubleDispose_ShouldBeSafeAndIdempotent()
    {
        var channel = new SagaAuditChannel(capacity: 10);

        var ex1 = Record.Exception(() => channel.Dispose());
        var ex2 = Record.Exception(() => channel.Dispose());

        Assert.Null(ex1);
        Assert.Null(ex2);
    }

    #endregion

    #region 2. Inbox Causality Guard & Poison Message Failures (SagaInboxEntityState)

    [Fact]
    public void Inbox_OutOfOrderEvent_PreVersionGreaterThanLastApplied_ShouldReturnDeferredOutOfOrder()
    {
        var state = new SagaInboxEntityState
        {
            EntityType = ESagaEntityType.Device,
            KeyHash = 9999L,
            LastAppliedVersion = 3
        };

        var result = state.EvaluateTransition(preVersion: 5, postVersion: 6);

        Assert.Equal(ESagaInboxProcessingResult.DeferredOutOfOrder, result);
        Assert.Equal(3, state.LastAppliedVersion);
    }

    [Fact]
    public void Inbox_StaleAndLateMessages_PostVersionLessThanOrEqualToLastApplied_ShouldDropAsDuplicate()
    {
        var state = new SagaInboxEntityState
        {
            EntityType = ESagaEntityType.Account,
            KeyHash = 1001L,
            LastAppliedVersion = 10
        };

        var staleResult = state.EvaluateTransition(preVersion: 1, postVersion: 2);
        Assert.Equal(ESagaInboxProcessingResult.DuplicateDropped, staleResult);

        var replayResult = state.EvaluateTransition(preVersion: 9, postVersion: 10);
        Assert.Equal(ESagaInboxProcessingResult.DuplicateDropped, replayResult);

        Assert.Equal(10, state.LastAppliedVersion);
    }

    [Fact]
    public void Inbox_GenesisConflict_WhenEntityAlreadyExists_GenesisEventShouldBeDroppedAsDuplicate()
    {
        var state = new SagaInboxEntityState
        {
            EntityType = ESagaEntityType.Patient,
            KeyHash = 888L,
            LastAppliedVersion = 7
        };

        var result = state.EvaluateTransition(preVersion: 0, postVersion: 1);

        Assert.Equal(ESagaInboxProcessingResult.DuplicateDropped, result);
        Assert.Equal(7, state.LastAppliedVersion);
    }

    [Fact]
    public void Inbox_ConflictRejected_WhenInconsistentVersionRewrite_ShouldReturnConflictRejected()
    {
        var state = new SagaInboxEntityState
        {
            EntityType = ESagaEntityType.Transaction,
            KeyHash = 555L,
            LastAppliedVersion = 5
        };

        var result = state.EvaluateTransition(preVersion: 3, postVersion: 8);

        Assert.Equal(ESagaInboxProcessingResult.ConflictRejected, result);
        Assert.Equal(5, state.LastAppliedVersion);
    }

    [Fact]
    public void Inbox_RetryExhaustion_WhenReachingMaxRetries_ShouldTransitionToDeadLetterAndQuarantine()
    {
        var state = new SagaInboxEntityState
        {
            EntityType = ESagaEntityType.Account,
            KeyHash = 12345L,
            LastAppliedVersion = 1,
            IsQuarantined = false
        };

        var r1 = state.EvaluateTransitionWithRetry(preVersion: 3, postVersion: 4, currentRetryCount: 1, maxRetries: 3);
        Assert.Equal(ESagaInboxProcessingResult.DeferredOutOfOrder, r1);
        Assert.False(state.IsQuarantined);

        var r2 = state.EvaluateTransitionWithRetry(preVersion: 3, postVersion: 4, currentRetryCount: 2, maxRetries: 3);
        Assert.Equal(ESagaInboxProcessingResult.DeferredOutOfOrder, r2);
        Assert.False(state.IsQuarantined);

        var r3 = state.EvaluateTransitionWithRetry(preVersion: 3, postVersion: 4, currentRetryCount: 3, maxRetries: 3);
        Assert.Equal(ESagaInboxProcessingResult.DeadLetter, r3);
        Assert.True(state.IsQuarantined, "Entity must be marked as quarantined upon retry exhaustion");
    }

    [Fact]
    public void Inbox_QuarantinedEntity_SubsequentValidMessages_ShouldBeQuarantinedImmediately()
    {
        var state = new SagaInboxEntityState
        {
            EntityType = ESagaEntityType.Account,
            KeyHash = 12345L,
            LastAppliedVersion = 1,
            IsQuarantined = true
        };

        var result = state.EvaluateTransitionWithRetry(preVersion: 1, postVersion: 2, currentRetryCount: 0, maxRetries: 3);

        Assert.Equal(ESagaInboxProcessingResult.DeadLetter, result);
    }

    #endregion

    #region 3. Outbox & OCC Failures

    [Fact]
    public void SagaConcurrencyConflictException_ShouldPreserveExactMetadataAndFormatting()
    {
        var ex = new SagaConcurrencyConflictException(ESagaEntityType.Device, "DEV_SER_9021", expectedVersion: 8);

        Assert.Equal(ESagaEntityType.Device, ex.EntityType);
        Assert.Equal("DEV_SER_9021", ex.EntityKey);
        Assert.Equal(8, ex.ExpectedVersion);
        Assert.Contains("DEV_SER_9021", ex.Message);
        Assert.Contains("Expected version was 8", ex.Message);

        var innerEx = new InvalidOperationException("DB socket lost");
        var exWithInner = new SagaConcurrencyConflictException("Custom conflict msg", innerEx);
        Assert.Equal("Custom conflict msg", exWithInner.Message);
        Assert.Same(innerEx, exWithInner.InnerException);
        Assert.Equal(ESagaEntityType.Unknown, exWithInner.EntityType);
    }

    [Fact]
    public void PreExecutionContext_LifecycleAndBufferSafety_DoubleDisposeShouldBeSafe()
    {
        var testData = new List<string> { "item1", "item2", "item3", "item4", "item5" };
        var context = new SagaPreExecutionContext<string>(ESagaEntityType.Device, "devices", testData);

        Assert.Equal(5, context.Count);
        Assert.Equal(5, context.Items.Length);
        Assert.Equal("item1", context.Items[0]);
        Assert.Equal("item5", context.Items[4]);

        context.Dispose();
        Assert.True(context.Items.IsEmpty, "Items span must be empty after disposal");

        var ex = Record.Exception(() => context.Dispose());
        Assert.Null(ex);
    }

    #endregion

    #region 4. SagaKeyHasher Boundary & Extreme Tests

    [Fact]
    public void KeyHasher_BoundaryConditions_EmptyAndNullSpans_ShouldReturnZero()
    {
        long charHash = SagaKeyHasher.Hash64(ReadOnlySpan<char>.Empty);
        long byteHash = SagaKeyHasher.Hash64(ReadOnlySpan<byte>.Empty);

        Assert.Equal(0L, charHash);
        Assert.Equal(0L, byteHash);
    }

    [Fact]
    public void KeyHasher_ExtremePayload_10000Characters_ShouldComputeDeterministicHashWithoutStackOverflow()
    {
        var longKey = new string('A', 10000);

        long hash1 = SagaKeyHasher.Hash64(longKey.AsSpan());
        long hash2 = SagaKeyHasher.Hash64(longKey.AsSpan());
        long hash3 = SagaKeyHasher.Hash64(longKey.AsSpan());

        Assert.NotEqual(0L, hash1);
        Assert.Equal(hash1, hash2);
        Assert.Equal(hash2, hash3);
    }

    [Fact]
    public void KeyHasher_UnicodeAndAccents_VietnameseCharacters_ShouldBeDeterministicAndDivergent()
    {
        const string key1 = "BệnhNhân_NguyễnVănA#KhoaTimMạch🏥#Phòng101_Giường02";
        const string key2 = "BệnhNhân_NguyễnVănB#KhoaTimMạch🏥#Phòng101_Giường02";
        const string key3 = "BệnhNhân_NguyễnVănA#KhoaCấpCứu🏥#Phòng101_Giường02";

        long hash1A = SagaKeyHasher.Hash64(key1.AsSpan());
        long hash1B = SagaKeyHasher.Hash64(key1.AsSpan());
        long hash2 = SagaKeyHasher.Hash64(key2.AsSpan());
        long hash3 = SagaKeyHasher.Hash64(key3.AsSpan());

        Assert.NotEqual(0L, hash1A);
        Assert.Equal(hash1A, hash1B);

        Assert.NotEqual(hash1A, hash2);
        Assert.NotEqual(hash1A, hash3);
        Assert.NotEqual(hash2, hash3);
    }

    [Fact]
    public void KeyHasher_AvalancheEffect_SingleCharacterDifference_ShouldDivergeDrastically()
    {
        const string baseKey = "ORDER_TX_20261119_00000001";
        const string modifiedKey = "ORDER_TX_20261119_00000002";

        long hashA = SagaKeyHasher.Hash64(baseKey.AsSpan());
        long hashB = SagaKeyHasher.Hash64(modifiedKey.AsSpan());

        Assert.NotEqual(hashA, hashB);
        Assert.True(Math.Abs(hashA - hashB) > 1000000L);
    }

    #endregion

    #region 5. SagaMergeFusionEngine Edge Cases & Empty JSON Handling

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    public void FusionEngine_DeltaUpdate_EmptyOrWhitespaceJson_ShouldBeTreatedAsNoOp(string? deltaJson)
    {
        var audit = SagaMergeFusionEngine.FuseSingle(
            ESagaEntityType.Account,
            compositeKey: "ACC_500",
            isInsert: false,
            currentVersion: 4,
            deltaJson: deltaJson,
            actorId: "system");

        Assert.Equal(EMergeClassification.NoOp, audit.OperationType);
        Assert.True(audit.IsNoOp);
        Assert.Equal(3, audit.FromVersion);
        Assert.Equal(4, audit.ToVersion);
    }

    [Fact]
    public void FusionEngine_InsertNormalization_ZeroVersion_ShouldNormalizeToOne()
    {
        var audit = SagaMergeFusionEngine.FuseSingle(
            ESagaEntityType.Transaction,
            compositeKey: "TX_001",
            isInsert: true,
            currentVersion: 0,
            deltaJson: null,
            actorId: "gateway");

        Assert.Equal(EMergeClassification.Inserted, audit.OperationType);
        Assert.Equal(0, audit.FromVersion);
        Assert.Equal(1, audit.ToVersion);
        Assert.False(audit.IsNoOp);
    }

    #endregion
}
