using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Common.Extensions.NpOn.CommonDb.Connections;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.ICommonDb.Connections;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.ICommonDb.DbResults.Blocks;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Extensions.NpOn.ICommonDb.Transactions;
using Xunit.Abstractions;

namespace NpOn.Core.Tests;

[Collection("DriverGcBenchmarks")]
public sealed class CoreDataKernelAuditRegressionTests(ITestOutputHelper output)
{
    private sealed class StubConnectOption : NpOnDbConnectOption<StubConnectOption>
    {
        public override bool IsValid(string? propertyName = null) => true;
        public override bool IsConnectValid() => true;
    }

    private sealed class FakeTransaction : INpOnDbTransaction
    {
        public DbTransaction DbTransaction => null!;
        public bool CommitCalled { get; private set; }
        public bool RollbackCalled { get; private set; }
        public CancellationToken LastRollbackToken { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitCalled = true;
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCalled = true;
            LastRollbackToken = cancellationToken;
            return Task.CompletedTask;
        }

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingDriver : NpOnDbDriver
    {
        public CancellationToken? CapturedConnectToken { get; private set; }
        public FakeTransaction? LastTransaction { get; private set; }
        private bool _connected;

        public override string Name { get; set; } = "CapturingDriver";
        public override string Version { get; set; } = "1.0";
        public override bool IsValidSession => _connected;

        public CapturingDriver(INpOnConnectOption option) : base(option) { }

        public override Task ConnectAsync(CancellationToken cancellationToken)
        {
            CapturedConnectToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            _connected = true;
            return Task.CompletedTask;
        }

        public override Task DisconnectAsync()
        {
            _connected = false;
            return Task.CompletedTask;
        }

        protected override Task<INpOnDbTransaction> CreateTransaction(CancellationToken cancellationToken = default)
        {
            LastTransaction = new FakeTransaction();
            return Task.FromResult<INpOnDbTransaction>(LastTransaction);
        }

        public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>> RunTransactionWrapperAsync(
            Func<INpOnDbTransaction, Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>>> process,
            CancellationToken ct) => TransactionWrapper(process, ct);
    }

    public class HiddenBaseModel
    {
        public int Code { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    public sealed class HiddenDerivedAndPrivateSetterModel : HiddenBaseModel
    {
        public new string Code { get; set; } = string.Empty;
        public string InternalTag { get; private set; } = string.Empty;
        public int Count { get; internal set; }
    }

    public sealed class DelimiterCollisionModel
    {
        public string? A { get; set; }
        public string? C { get; set; }
    }

    private sealed class MockFlatAndRawTableWrapper : NpOnWrapperResult, INpOnTableWrapper
    {
        private readonly object?[]? _flat;
        private readonly IReadOnlyList<object[]>? _raw;
        private readonly IReadOnlyDictionary<string, int> _nameMap;
        private readonly int _rows;
        private readonly int _cols;

        public MockFlatAndRawTableWrapper(
            IReadOnlyDictionary<string, int> nameMap,
            object?[]? flatData = null,
            int rowCount = 0,
            int colCount = 0,
            IReadOnlyList<object[]>? rawData = null)
        {
            _nameMap = nameMap;
            _flat = flatData;
            _rows = rowCount;
            _cols = colCount;
            _raw = rawData;
            SetSuccess();
        }

        public IReadOnlyDictionary<int, INpOnRowWrapper?> RowWrappers => new Dictionary<int, INpOnRowWrapper?>();
        public INpOnCollectionWrapper CollectionWrappers => throw new NotSupportedException();
        public IReadOnlyDictionary<string, int>? NameToIndexMap => _nameMap;
        public object?[]? FlatData => _flat;
        public int RowCount => _rows;
        public int ColCount => _cols;
        public IReadOnlyList<object[]>? RawData => _raw;
    }

    [Fact]
    public void NpOnDbConnection_Open_ShouldPassNonCancelledToken()
    {
        var option = new StubConnectOption();
        var driver = new CapturingDriver(option);
        using var conn = new NpOnDbConnection<CapturingDriver>(driver);

        conn.Open();

        Assert.NotNull(driver.CapturedConnectToken);
        Assert.False(driver.CapturedConnectToken!.Value.IsCancellationRequested);
        Assert.Equal(ConnectionState.Open, conn.State);
    }

    [Fact]
    public async Task NpOnDbDriver_TransactionWrapper_ShouldRollbackWithUncancelledTokenWhenCallerCancels()
    {
        var option = new StubConnectOption();
        await using var driver = new CapturingDriver(option);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await driver.RunTransactionWrapperAsync(async _ =>
            {
                await cts.CancelAsync();
                cts.Token.ThrowIfCancellationRequested();
                return new Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>();
            }, cts.Token);
        });

        Assert.NotNull(driver.LastTransaction);
        Assert.True(driver.LastTransaction!.RollbackCalled);
        Assert.False(driver.LastTransaction.CommitCalled);
        Assert.False(driver.LastTransaction.LastRollbackToken.IsCancellationRequested);
    }

    [Fact]
    public void NpOnBlocksAndDataPage_ConcurrentDoubleDispose_ShouldBeAtomicAndIdempotent()
    {
        var blocks = new INpOnBlock[]
        {
            new Int64Block(64, hasNulls: true),
            new Int32Block(64, hasNulls: true),
            new DoubleBlock(64, hasNulls: true),
            new GuidBlock(64, hasNulls: true),
            new DateTimeBlock(64, hasNulls: true),
            new BooleanBlock(64, hasNulls: true),
            new StringBlock(64),
            new ObjectBlock(64)
        };

        var nameMap = new Dictionary<string, int>
        {
            ["c0"] = 0, ["c1"] = 1, ["c2"] = 2, ["c3"] = 3,
            ["c4"] = 4, ["c5"] = 5, ["c6"] = 6, ["c7"] = 7
        };
        var page = new NpOnDataPage(64, blocks, nameMap);

        Parallel.For(0, 32, _ =>
        {
            page.Dispose();
            foreach (var b in blocks)
                b.Dispose();
        });
    }

    [Fact]
    public void DynamicObjectMapper_DelimiterCollision_HiddenProp_And_L1ZeroAllocCache_ShouldWork()
    {
        string[] cols1 = ["a|b", "c"];
        string[] cols2 = ["a", "b|c"];

        var mapper1 = DynamicObjectMapper.GetOrCreateRowMapper<DelimiterCollisionModel>(cols1);
        var mapper2 = DynamicObjectMapper.GetOrCreateRowMapper<DelimiterCollisionModel>(cols2);
        Assert.NotSame(mapper1, mapper2);

        var buf1 = ArrayPool<object?>.Shared.Rent(2);
        buf1[0] = "ignored-ab";
        buf1[1] = "val-c";
        using (var res1 = new NpOnWrapperResult(cols1, 1, buf1))
        {
            var obj1 = mapper1(res1, 0);
            Assert.Null(obj1.A);
            Assert.Equal("val-c", obj1.C);
        }

        var buf2 = ArrayPool<object?>.Shared.Rent(2);
        buf2[0] = "val-a";
        buf2[1] = "ignored-bc";
        using (var res2 = new NpOnWrapperResult(cols2, 1, buf2))
        {
            var obj2 = mapper2(res2, 0);
            Assert.Equal("val-a", obj2.A);
            Assert.Null(obj2.C);
        }

        // Verify new-hidden property + private/internal setters work cleanly in DynamicObjectMapper
        string[] derivedCols = ["Code", "Label", "InternalTag", "Count"];
        var derivedMapper = DynamicObjectMapper.GetOrCreateRowMapper<HiddenDerivedAndPrivateSetterModel>(derivedCols);
        var derivedBuf = ArrayPool<object?>.Shared.Rent(4);
        derivedBuf[0] = "STR-CODE";
        derivedBuf[1] = "lbl";
        derivedBuf[2] = "priv-tag";
        derivedBuf[3] = 77;
        using (var resDerived = new NpOnWrapperResult(derivedCols, 1, derivedBuf))
        {
            var mapped = derivedMapper(resDerived, 0);
            Assert.Equal("STR-CODE", mapped.Code);
            Assert.Equal("lbl", mapped.Label);
            Assert.Equal("priv-tag", mapped.InternalTag);
            Assert.Equal(77, mapped.Count);
        }

        // Verify L1 reference cache hit allocates 0 bytes on repeated calls with same column list
        for (int i = 0; i < 100; i++)
            _ = DynamicObjectMapper.GetOrCreateRowMapper<DelimiterCollisionModel>(cols1);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            var cached = DynamicObjectMapper.GetOrCreateRowMapper<DelimiterCollisionModel>(cols1);
            if (!ReferenceEquals(cached, mapper1))
                throw new InvalidOperationException("L1 cache miss");
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);
    }

    [Fact]
    public void WrapperResultToObjectExtensions_PrivateSettersAndHiddenProps_ShouldMapAcrossFlatRawAndRowPaths()
    {
        var nameMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Code"] = 0,
            ["Label"] = 1,
            ["InternalTag"] = 2,
            ["Count"] = 3
        };

        // 1. FlatData path (also exercises string fast-path for both string and non-string input)
        object?[] flat = ["FLAT-01", 12345, "priv-flat", 9];
        using var flatTable = new MockFlatAndRawTableWrapper(nameMap, flatData: flat, rowCount: 1, colCount: 4);
        var flatList = flatTable.ToList<HiddenDerivedAndPrivateSetterModel>();
        Assert.NotNull(flatList);
        Assert.Single(flatList!);
        Assert.Equal("FLAT-01", flatList![0].Code);
        Assert.Equal("12345", flatList[0].Label);
        Assert.Equal("priv-flat", flatList[0].InternalTag);
        Assert.Equal(9, flatList[0].Count);

        // 2. RawData path
        var rawRows = new List<object[]> { new object[] { "RAW-02", "raw-lbl", "priv-raw", 11 } };
        using var rawTable = new MockFlatAndRawTableWrapper(nameMap, rawData: rawRows);
        var rawList = rawTable.ToList<HiddenDerivedAndPrivateSetterModel>();
        Assert.NotNull(rawList);
        Assert.Single(rawList!);
        Assert.Equal("RAW-02", rawList![0].Code);
        Assert.Equal("raw-lbl", rawList[0].Label);
        Assert.Equal("priv-raw", rawList[0].InternalTag);
        Assert.Equal(11, rawList[0].Count);

        // 3. RowWrapper path
        var cells = new Dictionary<string, INpOnCell>
        {
            ["Code"] = new NpOnCell<string>("ROW-03", DbType.String, "varchar"),
            ["Label"] = new NpOnCell<string>("row-lbl", DbType.String, "varchar"),
            ["InternalTag"] = new NpOnCell<string>("priv-row", DbType.String, "varchar"),
            ["Count"] = new NpOnCell<int>(13, DbType.Int32, "int4")
        };
        var rowTable = new MockTableWrapper([new MockRowWrapper(cells)]);
        var rowList = rowTable.ToList<HiddenDerivedAndPrivateSetterModel>();
        Assert.NotNull(rowList);
        Assert.Single(rowList!);
        Assert.Equal("ROW-03", rowList![0].Code);
        Assert.Equal("row-lbl", rowList[0].Label);
        Assert.Equal("priv-row", rowList[0].InternalTag);
        Assert.Equal(13, rowList[0].Count);
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void CoreKernel_Wave2_10000IterationBenchmarks_ShouldExceed10kOpsAndZeroGen2()
    {
        const int iterations = 10_000;
        var samples = new long[iterations];
        double tickToMs = 1000.0 / Stopwatch.Frequency;

        // --- Benchmark 1: DynamicObjectMapper (IL Emit + L1 zero-alloc cache) ---
        string[] cols = ["Code", "Label", "InternalTag", "Count"];
        var rented = ArrayPool<object?>.Shared.Rent(4);
        rented[0] = "C-100";
        rented[1] = "FastString";
        rented[2] = "Tag-A";
        rented[3] = 42;
        using var flatResult = new NpOnWrapperResult(cols, 1, rented);

        for (int i = 0; i < 500; i++)
        {
            var warmMapper = DynamicObjectMapper.GetOrCreateRowMapper<HiddenDerivedAndPrivateSetterModel>(cols);
            _ = warmMapper(flatResult, 0);
        }

        RunMeasuredBenchmark(
            "DynamicObjectMapper_IL_10k",
            iterations,
            samples,
            tickToMs,
            () =>
            {
                var mapper = DynamicObjectMapper.GetOrCreateRowMapper<HiddenDerivedAndPrivateSetterModel>(cols);
                var obj = mapper(flatResult, 0);
                if (obj.Count != 42) throw new InvalidOperationException();
            });

        // --- Benchmark 2: FlatDirectMapper (IL Emit + string fast-path) ---
        var nameMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Code"] = 0, ["Label"] = 1, ["InternalTag"] = 2, ["Count"] = 3
        };
        object?[] flatBuf = ["C-200", "FastFlatString", "Tag-B", 99];
        using var flatTable = new MockFlatAndRawTableWrapper(nameMap, flatData: flatBuf, rowCount: 1, colCount: 4);

        for (int i = 0; i < 500; i++)
            _ = flatTable.ToFirstOrDefault<HiddenDerivedAndPrivateSetterModel>();

        RunMeasuredBenchmark(
            "FlatDirectMapper_IL_StringFastPath_10k",
            iterations,
            samples,
            tickToMs,
            () =>
            {
                var obj = flatTable.ToFirstOrDefault<HiddenDerivedAndPrivateSetterModel>();
                if (obj == null || obj.Count != 99) throw new InvalidOperationException();
            });

        // --- Benchmark 3: Vectorized PageObjectMapper (IL Emit zero-boxing) ---
        var expectedId = Guid.CreateVersion7();
        var idBlock = new GuidBlock(1);
        idBlock.Buffer[0] = expectedId;
        var userBlock = new StringBlock(1);
        userBlock.Buffer[0] = "vec_user";
        var passBlock = new StringBlock(1);
        passBlock.Buffer[0] = "vec_pw";
        var statusBlock = new Int32Block(1);
        statusBlock.Buffer[0] = (int)ETestAccountStatus.Active;
        var pageMap = new Dictionary<string, int>
        {
            ["id"] = 0, ["username"] = 1, ["password"] = 2, ["status"] = 3
        };
        using var page = new NpOnDataPage(1, [idBlock, userBlock, passBlock, statusBlock], pageMap);
        var vecTable = new MockVectorTableWrapper([page], pageMap);

        for (int i = 0; i < 500; i++)
            _ = vecTable.ToFirstOrDefault<TestAccountRecord>();

        RunMeasuredBenchmark(
            "PageObjectMapper_IL_ZeroBoxing_10k",
            iterations,
            samples,
            tickToMs,
            () =>
            {
                var obj = vecTable.ToFirstOrDefault<TestAccountRecord>();
                if (obj == null || obj.Id != expectedId) throw new InvalidOperationException();
            });

        // --- Benchmark 4: ObjectPoolStore Rent/Return ---
        var poolStore = new ObjectPoolStore();
        var pool = poolStore.GetPool(() => new HiddenDerivedAndPrivateSetterModel());
        for (int i = 0; i < 500; i++)
        {
            var item = pool.Get();
            pool.Return(item);
        }

        RunMeasuredBenchmark(
            "ObjectPoolStore_RentReturn_10k",
            iterations,
            samples,
            tickToMs,
            () =>
            {
                var item = pool.Get();
                pool.Return(item);
            },
            assertZeroAlloc: true);
    }

    private void RunMeasuredBenchmark(
        string name,
        int iterations,
        long[] samples,
        double tickToMs,
        Action action,
        bool assertZeroAlloc = false)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long heapBefore = GC.GetTotalMemory(forceFullCollection: false);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        long totalStart = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            samples[i] = Stopwatch.GetTimestamp() - t0;
        }
        long totalElapsedTicks = Stopwatch.GetTimestamp() - totalStart;

        long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        long heapDelta = GC.GetTotalMemory(forceFullCollection: false) - heapBefore;
        int gen0Delta = GC.CollectionCount(0) - gen0Before;
        int gen1Delta = GC.CollectionCount(1) - gen1Before;
        int gen2Delta = GC.CollectionCount(2) - gen2Before;

        Array.Sort(samples);
        double totalSec = Math.Max(1e-6, totalElapsedTicks / (double)Stopwatch.Frequency);
        double opsPerSec = iterations / totalSec;
        double meanMs = (totalElapsedTicks * tickToMs) / iterations;
        double p95Ms = samples[(int)(iterations * 0.95)] * tickToMs;
        double p99Ms = samples[(int)(iterations * 0.99)] * tickToMs;

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[WAVE2-CORE-BENCH] Name={name} Iters={iterations} OpsPerSec={opsPerSec:F0} MeanMs={meanMs:F6} P95Ms={p95Ms:F6} P99Ms={p99Ms:F6} GC={gen0Delta}/{gen1Delta}/{gen2Delta} ThreadAllocKB={allocDelta / 1024.0:F2} HeapDeltaKB={heapDelta / 1024.0:F2}"));

        Assert.Equal(0, gen2Delta);
        Assert.True(opsPerSec > 10_000, $"{name}: Expected > 10,000 ops/sec, got {opsPerSec:F0}");
        if (assertZeroAlloc)
        {
            Assert.Equal(0L, allocDelta);
        }
    }
}
