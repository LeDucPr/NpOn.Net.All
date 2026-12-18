using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Cassandra;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonDb.Results;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;
using Common.Infrastructures.DbFactories.NpOn.MssqlFactory;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Common.Infrastructures.DbFactories.NpOn.RedisFactory;
using Common.Infrastructures.NpOn.CassandraExtCm.Results;
using Common.Infrastructures.NpOn.ClickHouseExtCm.Results;
using Common.Infrastructures.NpOn.DuckDbExtCm.Connections;
using Common.Infrastructures.NpOn.DuckDbExtCm.Results;
using Common.Infrastructures.NpOn.ElasticSearchExtCm.Connections;
using Common.Infrastructures.NpOn.MinIoExtCm.Connections;
using Common.Infrastructures.NpOn.MongoDbExtCm.Connections;
using Common.Infrastructures.NpOn.MqttExtCm.Connections;
using Common.Infrastructures.NpOn.MssqlExtCm.Connections;
using Common.Infrastructures.NpOn.MssqlExtCm.Results;
using Common.Infrastructures.NpOn.MySqlExtCm.Results;
using Common.Infrastructures.NpOn.NatsExtCm.Connections;
using Common.Infrastructures.NpOn.Neo4JExtCm.Connections;
using Common.Infrastructures.NpOn.PostgresExtCm.Connections;
using Common.Infrastructures.NpOn.PostgresExtCm.Results;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using Common.Infrastructures.NpOn.RedisExtCm.Connections;
using Common.Infrastructures.NpOn.SqliteExtCm.Connections;
using Common.Infrastructures.NpOn.SqliteExtCm.Results;
using Common.Infrastructures.NpOn.YugaByteExtCm.Results;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Connections;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Results;
using NpOn.Core.Tests.Infrastructure;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;
using Xunit.Abstractions;

namespace NpOn.Core.Tests;

[Collection("DriverGcBenchmarks")]
public sealed class DriverHardeningAuditRegressionTests(ITestOutputHelper output)
{
    [TableLoader("dbo.audit_mssql_item")]
    public sealed record MssqlParamTestDomain : BaseDomain
    {
        [Field("id")] [Pk("id")] public Guid Id { get; set; }
        [Field("title")] public string Title { get; set; } = string.Empty;
        [Field("amount")] public int Amount { get; set; }

        protected override void FieldMapper() { }
    }

    private sealed class MinimalTestDataReader(string[] names, Type[] types) : DbDataReader
    {
        public override int FieldCount => names.Length;
        public override string GetName(int ordinal) => names[ordinal];
        public override Type GetFieldType(int ordinal) => types[ordinal];
        public override object GetValue(int ordinal) => DBNull.Value;
        public override bool Read() => false;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => DBNull.Value;
        public override bool GetBoolean(int ordinal) => false;
        public override byte GetByte(int ordinal) => 0;
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => '\0';
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override string GetDataTypeName(int ordinal) => types[ordinal].Name;
        public override DateTime GetDateTime(int ordinal) => DateTime.MinValue;
        public override decimal GetDecimal(int ordinal) => 0;
        public override double GetDouble(int ordinal) => 0;
        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
        public override float GetFloat(int ordinal) => 0;
        public override Guid GetGuid(int ordinal) => Guid.Empty;
        public override short GetInt16(int ordinal) => 0;
        public override int GetInt32(int ordinal) => 0;
        public override long GetInt64(int ordinal) => 0;
        public override int GetOrdinal(string name) => Array.IndexOf(names, name);
        public override string GetString(int ordinal) => string.Empty;
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override bool NextResult() => false;
    }

    private sealed class MockRabbitMqConnectionForTransport : IRabbitMqConnection
    {
        public int ReturnCount;
        public IChannel Channel => new StubOpenChannel();
        public string RoutingKey => "test.key";
        public string ExchangeName => "test.exchange";
        public bool IsConnected => true;

        public event Func<Task>? ReconnectedAsync;
        public event Func<BasicReturnEventArgs, Task>? MessageReturnedAsync;

        public Task FireMessageReturnedAsync(BasicReturnEventArgs args) =>
            MessageReturnedAsync?.Invoke(args) ?? Task.CompletedTask;

        public Task<bool> EnsureConnectedAsync() => Task.FromResult(true);
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<IChannel> RentPublishChannelAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IChannel>(new StubOpenChannel());
        public ValueTask ReturnPublishChannelAsync(IChannel channel)
        {
            Interlocked.Increment(ref ReturnCount);
            return ValueTask.CompletedTask;
        }
        public Task<IChannel> CreateConsumerChannelAsync(ushort consumerDispatchConcurrency = 1, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string> AddDefaultQueue(string exchangeName, string queueName, bool isCreateNewExchangeWhenExisted = false, bool isCreateNewQueueWhenExisted = false, string? topicRoutingKey = null, ERabbitMqExchangeType exchangeType = ERabbitMqExchangeType.Direct) =>
            Task.FromResult(queueName);
        public Task AddQueue(RabbitMqQueueProperty property, bool isCreateNewExchangeWhenExisted = false, bool isCreateNewQueueWhenExisted = false) =>
            Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class StubOpenChannel : IChannel
        {
            public bool IsOpen => true;
            public bool IsClosed => false;
            public int ChannelNumber => 1;
            public ShutdownEventArgs? CloseReason => null;
            public IBasicProperties? DefaultBasicProperties => null;
            public IAsyncBasicConsumer? DefaultConsumer { get; set; }
            public TimeSpan ContinuationTimeout { get; set; } = TimeSpan.FromSeconds(5);
            public string? CurrentQueue => null;
            public ValueTask<ulong> GetNextPublishSequenceNumberAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(1UL);
            public event AsyncEventHandler<BasicAckEventArgs>? BasicAcksAsync { add { } remove { } }
            public event AsyncEventHandler<BasicNackEventArgs>? BasicNacksAsync { add { } remove { } }
            public event AsyncEventHandler<BasicReturnEventArgs>? BasicReturnAsync { add { } remove { } }
            public event AsyncEventHandler<CallbackExceptionEventArgs>? CallbackExceptionAsync { add { } remove { } }
            public event AsyncEventHandler<FlowControlEventArgs>? FlowControlAsync { add { } remove { } }
            public event AsyncEventHandler<ShutdownEventArgs>? ChannelShutdownAsync { add { } remove { } }
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CloseAsync(ushort replyCode = 200, string replyText = "Goodbye", bool abort = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task CloseAsync(ShutdownEventArgs reason, bool abort, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task AbortAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public ValueTask BasicAckAsync(ulong deliveryTag, bool multiple, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
            public Task BasicCancelAsync(string consumerTag, bool noWait = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task<string> BasicConsumeAsync(string queue, bool autoAck, string consumerTag, bool noLocal, bool exclusive, IDictionary<string, object?>? arguments, IAsyncBasicConsumer consumer, CancellationToken cancellationToken = default) => throw new NotImplementedException();
            public Task<BasicGetResult?> BasicGetAsync(string queue, bool autoAck, CancellationToken cancellationToken = default) => throw new NotImplementedException();
            public ValueTask BasicNackAsync(ulong deliveryTag, bool multiple, bool requeue, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
            public ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey, bool mandatory, TProperties basicProperties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader => ValueTask.CompletedTask;
            public ValueTask BasicPublishAsync<TProperties>(CachedString exchange, CachedString routingKey, bool mandatory, TProperties basicProperties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader => ValueTask.CompletedTask;
            public Task BasicQosAsync(uint prefetchSize, ushort prefetchCount, bool global, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public ValueTask BasicRejectAsync(ulong deliveryTag, bool requeue, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
            public Task ExchangeBindAsync(string destination, string source, string routingKey, IDictionary<string, object?>? arguments = null, bool noWait = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task ExchangeDeclareAsync(string exchange, string type, bool durable = false, bool autoDelete = false, IDictionary<string, object?>? arguments = null, bool passive = false, bool noWait = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task ExchangeDeclarePassiveAsync(string exchange, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task ExchangeDeleteAsync(string exchange, bool ifUnused = false, bool noWait = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task ExchangeUnbindAsync(string destination, string source, string routingKey, IDictionary<string, object?>? arguments = null, bool noWait = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task QueueBindAsync(string queue, string exchange, string routingKey, IDictionary<string, object?>? arguments = null, bool noWait = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task<QueueDeclareOk> QueueDeclareAsync(string queue = "", bool durable = false, bool exclusive = false, bool autoDelete = false, IDictionary<string, object?>? arguments = null, bool passive = false, bool noWait = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
            public Task<QueueDeclareOk> QueueDeclarePassiveAsync(string queue, CancellationToken cancellationToken = default) => throw new NotImplementedException();
            public Task<uint> QueueDeleteAsync(string queue, bool ifUnused = false, bool ifEmpty = false, bool noWait = false, CancellationToken cancellationToken = default) => Task.FromResult(0u);
            public Task<uint> QueuePurgeAsync(string queue, CancellationToken cancellationToken = default) => Task.FromResult(0u);
            public Task QueueUnbindAsync(string queue, string exchange, string routingKey, IDictionary<string, object?>? arguments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task<uint> MessageCountAsync(string queue, CancellationToken cancellationToken = default) => Task.FromResult(0u);
            public Task<uint> ConsumerCountAsync(string queue, CancellationToken cancellationToken = default) => Task.FromResult(0u);
            public Task TxCommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task TxRollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task TxSelectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    [Fact]
    public void AllPooledResultSetWrappers_ConcurrentDoubleDispose_ShouldReturnToPoolExactlyOnce()
    {
        static void VerifySinglePoolReturn<TWrapper>(TWrapper wrapper, Action<TWrapper, Action<TWrapper>> setCallback)
            where TWrapper : IDisposable
        {
            int calls = 0;
            setCallback(wrapper, _ => Interlocked.Increment(ref calls));
            Parallel.For(0, 16, _ => wrapper.Dispose());
            Assert.Equal(1, calls);
        }

        VerifySinglePoolReturn(new PostgresResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);
        VerifySinglePoolReturn<PostgresResultSetWrapper>(new YugaByteResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);
        VerifySinglePoolReturn(new CassandraResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);
        VerifySinglePoolReturn(new ClickHouseResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);
        VerifySinglePoolReturn(new MssqlResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);
        VerifySinglePoolReturn(new MySqlResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);
        VerifySinglePoolReturn(new SqliteResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);
        VerifySinglePoolReturn(new DuckDbResultSetWrapper(), (w, cb) => w.ReturnToPool = cb);

        var zmq = new ZeroMqResultSetWrapper("payload-to-clear");
        int zmqCalls = 0;
        zmq.ReturnToPool = _ => Interlocked.Increment(ref zmqCalls);
        Parallel.For(0, 16, _ => zmq.Dispose());
        Assert.Equal(1, zmqCalls);
        Assert.Null(zmq.Payload);
    }

    [Fact]
    public void MssqlFactoryWrapper_CommandBuilder_ShouldConvertSqlParametersWithoutInvalidCast()
    {
        var option = new MssqlConnectOption()
            .SetConnectionString("Server=127.0.0.1,1433;Database=test;User Id=sa;Password=x;TrustServerCertificate=True;");
        var factory = new MssqlFactoryWrapper(option, connectionNumber: 1);

        var domain = new MssqlParamTestDomain
        {
            Id = Guid.CreateVersion7(),
            Title = "audit-item",
            Amount = 500
        };

        var insertCmd = Assert.IsAssignableFrom<INpOnDbCommand>(factory.CommandBuilder([domain], ERepositoryAction.Add));
        Assert.NotNull(insertCmd.Parameters);
        Assert.Equal(3, insertCmd.Parameters!.Count);
        Assert.All(insertCmd.Parameters, p => Assert.IsType<NpOnDbCommandParam<SqlDbType>>(p));

        var updateCmd = Assert.IsAssignableFrom<INpOnDbCommand>(factory.CommandBuilder([domain], ERepositoryAction.Update));
        Assert.NotNull(updateCmd.Parameters);
        Assert.Equal(3, updateCmd.Parameters!.Count);

        var deleteCmd = Assert.IsAssignableFrom<INpOnDbCommand>(factory.CommandBuilder([domain], ERepositoryAction.Delete));
        Assert.NotNull(deleteCmd.Parameters);
        Assert.Single(deleteCmd.Parameters!);
    }

    [Fact]
    public void MssqlMappingExtensions_ArrayRowMapperCache_ShouldShareCompiledDelegateByFieldCount()
    {
        using var r1 = new MinimalTestDataReader(["id", "name"], [typeof(int), typeof(string)]);
        using var r2 = new MinimalTestDataReader(["other_a", "other_b"], [typeof(Guid), typeof(DateTime)]);

        var m1 = MssqlMappingExtensions.GetOrCreateArrayRowMapper(r1);
        var m2 = MssqlMappingExtensions.GetOrCreateArrayRowMapper(r2);

        Assert.Same(m1, m2);
    }

    [Fact]
    public void CassandraUtils_22CqlParity_ShouldConvertTimeSpanToLocalTimeAndStringToDuration()
    {
        var ts = new TimeSpan(0, 14, 30, 45, 250);
        object? cqlTime = CassandraUtils.ConvertToCassandraParameterValue(ts, ECassandraDbType.Time);
        var localTime = Assert.IsType<LocalTime>(cqlTime);
        Assert.Equal(14, localTime.Hour);
        Assert.Equal(30, localTime.Minute);
        Assert.Equal(45, localTime.Second);

        object? cqlDuration = CassandraUtils.ConvertToCassandraParameterValue("1mo2d3h", ECassandraDbType.Duration);
        var duration = Assert.IsType<Duration>(cqlDuration);
        Assert.Equal(1, duration.Months);
        Assert.Equal(2, duration.Days);
    }

    [Fact]
    public async Task MessagingAndNoSqlDrivers_DisposedGuard_ShouldBeIdempotentAndBlockZombieReconnect()
    {
        var zmq = new ZeroMqDriver(new ZeroMqConnectOption().SetConnectionString("tcp://127.0.0.1:59991"));
        zmq.Dispose();
        zmq.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => zmq.ConnectAsync());

        var mqtt = new MqttDriver(new MqttConnectOptions().SetBroker("127.0.0.1", 19991));
        mqtt.Dispose();
        await mqtt.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => mqtt.ConnectAsync());

        var nats = new NatsDriver(new NatsConnectOptions().SetUrl("nats://127.0.0.1:19992"));
        nats.Dispose();
        await nats.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => nats.ConnectAsync());

        var es = new ElasticSearchDriver(new ElasticSearchConnectOption().SetConnectionString("http://127.0.0.1:19993"));
        await es.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => es.ConnectAsync(CancellationToken.None));

        var minio = new MinIoDriver(new MinIoConnectOptions().SetEndpoint("127.0.0.1:19994").SetCredentials("a", "b"));
        await minio.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => minio.ConnectAsync(CancellationToken.None));

        var mongoOpt = new MongoNpOnDbConnectOption();
        mongoOpt.SetConnectionString("mongodb://127.0.0.1:27017");
        mongoOpt.SetDatabaseName("test");
        var mongo = new MongoDbDriver(mongoOpt);
        await mongo.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => mongo.ConnectAsync(CancellationToken.None));

        var neo4j = new Neo4JDriver(new Neo4JConnectOption().SetConnectionString("bolt://127.0.0.1:7687"));
        await neo4j.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => neo4j.ConnectAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RabbitMqSagaOutboxTransport_BatchSessionDoubleDispose_And_ByteArrayReturnHeader_ShouldBeSafe()
    {
        var mockConn = new MockRabbitMqConnectionForTransport();
        using var transport = new RabbitMqSagaOutboxTransport(mockConn);
        var opts = new SagaOutboxRelayOptions();

        var session = await transport.BeginBatchSessionAsync(opts);
        Assert.NotNull(session);
        await session!.DisposeAsync();
        await session.DisposeAsync();
        Assert.Equal(1, mockConn.ReturnCount);

        long? capturedOutboxId = null;
        transport.MessageReturnedAsync += (_, outboxId, _) =>
        {
            capturedOutboxId = outboxId;
            return Task.CompletedTask;
        };

        var props = new BasicProperties
        {
            MessageId = Guid.NewGuid().ToString("D"),
            Headers = new Dictionary<string, object?>
            {
                ["x-outbox-id"] = Encoding.UTF8.GetBytes("987654321")
            }
        };
        await mockConn.FireMessageReturnedAsync(new BasicReturnEventArgs(
            replyCode: 312,
            replyText: "NO_ROUTE",
            exchange: "test.exchange",
            routingKey: "missing.key",
            basicProperties: props,
            body: ReadOnlyMemory<byte>.Empty));

        Assert.Equal(987654321L, capturedOutboxId);
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public async Task Wave2_Drivers_ReleaseBenchmarks_InMemoryAndLiveContainers()
    {
        const int hotIterations = 10_000;
        var samples = new long[hotIterations];
        double tickToMs = 1000.0 / Stopwatch.Frequency;

        // 1. SQLite in-memory UDAL + Dynamic IL Emit (1,000 queries)
        var sqlitePool = new ObjectPoolStore();
        await using (var sqliteDriver = new SqliteDriver(
            new SqliteConnectOptions().SetConnectionString("Data Source=:memory:"), sqlitePool))
        {
            await sqliteDriver.ConnectAsync(CancellationToken.None);
            using (await sqliteDriver.Execute(new NpOnDbCommand(EDb.Sqlite,
                "CREATE TABLE bench_items (id INTEGER PRIMARY KEY, name TEXT, score REAL);"))) { }
            using (await sqliteDriver.Execute(new NpOnDbCommand(EDb.Sqlite,
                "INSERT INTO bench_items (id, name, score) VALUES (1, 'alpha', 99.5), (2, 'beta', 88.25);"))) { }

            var selectCmd = new NpOnDbCommand(EDb.Sqlite, "SELECT id, name, score FROM bench_items;");
            for (int i = 0; i < 50; i++)
            {
                using var w = await sqliteDriver.Execute(selectCmd);
                _ = w.ToList<SqliteBenchDto>();
            }

            await RunMeasuredAsyncBenchmark(
                "Sqlite_InMemory_Query+ILEmitMap_1000",
                1_000,
                tickToMs,
                async () =>
                {
                    using var w = await sqliteDriver.Execute(selectCmd);
                    var list = w.ToList<SqliteBenchDto>();
                    if (list == null || list.Count != 2) throw new InvalidOperationException();
                });
        }

        // 2. DuckDB in-memory UDAL + Native Appender BulkInsert (10,000 rows) + Query
        var duckPool = new ObjectPoolStore();
        await using (var duckDriver = new DuckDbDriver(
            new DuckDbConnectOptions().SetConnectionString("DataSource=:memory:"), duckPool))
        {
            await duckDriver.ConnectAsync(CancellationToken.None);
            using (await duckDriver.Execute(new NpOnDbCommand(EDb.DuckDb,
                "CREATE TABLE duck_bench (id BIGINT, name VARCHAR, score DOUBLE);"))) { }

            var bulkRows = new object?[10_000][];
            for (int i = 0; i < bulkRows.Length; i++)
                bulkRows[i] = [(long)i, $"row_{i}", i * 0.5];

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long memBefore = GC.GetTotalMemory(false);
            var sw = Stopwatch.StartNew();
            using (var res = await duckDriver.BulkInsertAsync("duck_bench", bulkRows))
            {
                Assert.True(res.Status, res.ErrorMessage);
            }
            sw.Stop();
            double rowsPerSec = 10_000 / Math.Max(1e-6, sw.Elapsed.TotalSeconds);
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[WAVE2-DRIVER-BENCH] Name=DuckDb_NativeAppender_BulkInsert_10kRows Rows=10000 RowsPerSec={rowsPerSec:F0} ElapsedMs={sw.Elapsed.TotalMilliseconds:F2} GC={GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2} HeapDeltaKB={(GC.GetTotalMemory(false) - memBefore) / 1024.0:F2}"));
        }

        // 3. PostgresRowMapper IL Emit 10,000 iterations (isolated zero-Gen2)
        var pgSchema = new Dictionary<string, NpOnColumnSchemaInfo>
        {
            ["id"] = new("id", typeof(Guid), "uuid", true),
            ["username"] = new("username", typeof(string), "varchar", false),
            ["score"] = new("score", typeof(int), "int4", false)
        };
        var pgMap = new Dictionary<string, int> { ["id"] = 0, ["username"] = 1, ["score"] = 2 };
        var pgRowMapper = PostgresMappingExtensions.CreateRowMapper(pgSchema, pgMap);
        var pgSampleRow = new object[] { Guid.CreateVersion7(), "bench_user", 777 };
        for (int i = 0; i < 500; i++) _ = pgRowMapper(pgSampleRow);

        RunMeasuredSyncBenchmark(
            "Postgres_IL_CreateRowMapper_10k",
            hotIterations,
            samples,
            tickToMs,
            () =>
            {
                var cells = pgRowMapper(pgSampleRow);
                if (cells.Count != 3) throw new InvalidOperationException();
            });

        // 4. Live PostgreSQL (if local container reachable)
        if (LiveTestEndpoints.CheckPostgresOrSkip(output))
        {
            var pgOpt = new PostgresConnectOption().SetConnectionString(LiveTestEndpoints.PostgresVerifyConnStr);
            var poolStore = new ObjectPoolStore();
            await using var pgDriver = new PostgresDriver(pgOpt, poolStore);
            await pgDriver.ConnectAsync(CancellationToken.None);

            var pgCmd = new NpOnDbCommand(EDb.Postgres, "SELECT 1::bigint AS id, 'bench'::text AS name, 42.5::double precision AS score;");
            for (int i = 0; i < 25; i++)
            {
                using var w = await pgDriver.Execute(pgCmd);
                _ = w.ToFirstOrDefault<SqliteBenchDto>();
            }

            await RunMeasuredAsyncBenchmark(
                "Postgres_Live_Query+ColumnarPageMap_500",
                500,
                tickToMs,
                async () =>
                {
                    using var w = await pgDriver.Execute(pgCmd);
                    var dto = w.ToFirstOrDefault<SqliteBenchDto>();
                    if (dto == null || dto.Id != 1) throw new InvalidOperationException();
                });
        }

        // 5. Live Dragonfly/Redis atomic Lua INCR+EXPIRE (if local container reachable)
        if (LiveTestEndpoints.CheckRedisOrSkip(output))
        {
            var redisOpt = new RedisConnectOption().SetConnectionString(LiveTestEndpoints.RedisConnStr);
            await using var redisDriver = new RedisDriver(redisOpt);
            await redisDriver.ConnectAsync(CancellationToken.None);

            string benchKey = $"npon:wave2:bench:{Guid.NewGuid():N}";
            try
            {
                var incrCmd = Common.Infrastructures.NpOn.RedisExtCm.Commands.RedisDbCommand
                    .CreateStringIncrement(benchKey, 1, TimeSpan.FromSeconds(30));

                for (int i = 0; i < 25; i++)
                    using (await redisDriver.Execute(incrCmd)) { }

                await RunMeasuredAsyncBenchmark(
                    "Redis_Live_AtomicLuaIncrExpire_500",
                    500,
                    tickToMs,
                    async () =>
                    {
                        using var res = await redisDriver.Execute(incrCmd);
                        if (!res.Status) throw new InvalidOperationException(res.ErrorMessage);
                    });
            }
            finally
            {
                var delCmd = new Common.Infrastructures.NpOn.RedisExtCm.Commands.RedisDbCommand(benchKey, ERedisCommand.Delete);
                using (await redisDriver.Execute(delCmd)) { }
            }
        }

        // 6. Live ClickHouse query (if local container reachable)
        if (LiveTestEndpoints.CheckClickHouseOrSkip(output))
        {
            var chOpt = new Common.Infrastructures.NpOn.ClickHouseExtCm.Connections.ClickHouseConnectOption()
                .SetConnectionString(LiveTestEndpoints.ClickHouseConnStr);
            var chPool = new ObjectPoolStore();
            await using var chDriver = new Common.Infrastructures.NpOn.ClickHouseExtCm.Connections.ClickHouseDriver(chOpt, chPool);
            try
            {
                await chDriver.ConnectAsync(CancellationToken.None);
                var chCmd = new NpOnDbCommand(EDb.ClickHouse, "SELECT toInt64(1) AS id, 'ch_bench' AS name, toFloat64(9.5) AS score;");
                for (int i = 0; i < 10; i++)
                {
                    using var w = await chDriver.Execute(chCmd);
                    _ = w.ToFirstOrDefault<SqliteBenchDto>();
                }

                await RunMeasuredAsyncBenchmark(
                    "ClickHouse_Live_Query+Map_200",
                    200,
                    tickToMs,
                    async () =>
                    {
                        using var w = await chDriver.Execute(chCmd);
                        var dto = w.ToFirstOrDefault<SqliteBenchDto>();
                        if (dto == null || dto.Id != 1) throw new InvalidOperationException();
                    });
            }
            catch (Exception ex)
            {
                output.WriteLine($"[SKIP-LIVE] ClickHouse live benchmark skipped: {ex.Message}");
            }
        }
    }

    private sealed class SqliteBenchDto
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public double Score { get; set; }
    }

    private void RunMeasuredSyncBenchmark(string name, int iterations, long[] samples, double tickToMs, Action action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long heapBefore = GC.GetTotalMemory(false);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            samples[i] = Stopwatch.GetTimestamp() - t0;
        }
        long elapsedTicks = Stopwatch.GetTimestamp() - start;

        long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        long heapDelta = GC.GetTotalMemory(false) - heapBefore;
        int gen0 = GC.CollectionCount(0) - g0;
        int gen1 = GC.CollectionCount(1) - g1;
        int gen2 = GC.CollectionCount(2) - g2;

        Array.Sort(samples);
        double opsPerSec = iterations / Math.Max(1e-6, elapsedTicks / (double)Stopwatch.Frequency);
        double meanMs = (elapsedTicks * tickToMs) / iterations;
        double p95Ms = samples[(int)(iterations * 0.95)] * tickToMs;
        double p99Ms = samples[(int)(iterations * 0.99)] * tickToMs;

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[WAVE2-DRIVER-BENCH] Name={name} Iters={iterations} OpsPerSec={opsPerSec:F0} MeanMs={meanMs:F6} P95Ms={p95Ms:F6} P99Ms={p99Ms:F6} GC={gen0}/{gen1}/{gen2} ThreadAllocKB={allocDelta / 1024.0:F2} HeapDeltaKB={heapDelta / 1024.0:F2}"));

        Assert.Equal(0, gen2);
        Assert.True(opsPerSec > 10_000, $"{name}: Expected > 10,000 ops/sec, got {opsPerSec:F0}");
    }

    private async Task RunMeasuredAsyncBenchmark(string name, int iterations, double tickToMs, Func<Task> action)
    {
        var samples = new long[iterations];
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long heapBefore = GC.GetTotalMemory(false);

        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            await action().ConfigureAwait(false);
            samples[i] = Stopwatch.GetTimestamp() - t0;
        }
        long elapsedTicks = Stopwatch.GetTimestamp() - start;

        long heapDelta = GC.GetTotalMemory(false) - heapBefore;
        int gen0 = GC.CollectionCount(0) - g0;
        int gen1 = GC.CollectionCount(1) - g1;
        int gen2 = GC.CollectionCount(2) - g2;

        Array.Sort(samples);
        double opsPerSec = iterations / Math.Max(1e-6, elapsedTicks / (double)Stopwatch.Frequency);
        double meanMs = (elapsedTicks * tickToMs) / iterations;
        double p95Ms = samples[(int)(iterations * 0.95)] * tickToMs;
        double p99Ms = samples[(int)(iterations * 0.99)] * tickToMs;

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[WAVE2-DRIVER-BENCH] Name={name} Iters={iterations} OpsPerSec={opsPerSec:F0} MeanMs={meanMs:F4} P95Ms={p95Ms:F4} P99Ms={p99Ms:F4} GC={gen0}/{gen1}/{gen2} HeapDeltaKB={heapDelta / 1024.0:F2}"));
    }
}
