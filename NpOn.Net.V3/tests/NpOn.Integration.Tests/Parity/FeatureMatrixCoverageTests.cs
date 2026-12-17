using System.Globalization;
using System.Text;
using Common.Extensions.NpOn.BaseDbFactory.Saga;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectCachings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.DuckDbFactory;
using Common.Infrastructures.NpOn.ClickHouseExtCm.Connections;
using Common.Infrastructures.NpOn.MssqlExtCm.Connections;
using Common.Infrastructures.NpOn.MySqlExtCm.Connections;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Events;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Receivers;
using Common.Infrastructures.NpOn.YugaByteExtCm.Connections;
using Microsoft.Extensions.DependencyInjection;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Integration.Tests.Infrastructure;
using ProtoBuf;

namespace NpOn.Integration.Tests.Parity;

public sealed class FeatureMatrixCoverageTests
{
    private const string TestS2SSecret = "NpOn-FeatureMatrix-Test-Secret-Key-Exceeds-32Bytes-2026!";

    [Theory]
    [InlineData("ex1", "q1", null, "ex1_q1_ex1.q1")]
    [InlineData("ex1", "q1", "custom.rk", "ex1_q1_custom.rk")]
    [InlineData("NpOn.Account", "Login", "", "NpOn.Account_Login")]
    [InlineData("", "q1", "rk", "q1_rk")]
    [InlineData("ex1", "", "rk", "ex1_rk")]
    public void F1_RabbitMqConnection_BuildQueueCacheKey_ShouldBeDeterministic(
        string exchange, string queue, string? routingKey, string expected)
    {
        string actualRk = routingKey ?? $"{exchange}.{queue}";
        string key = RabbitMqConnection.BuildQueueCacheKey(exchange, queue, actualRk);
        Assert.Equal(expected, key);
    }

    [Fact]
    public void F1_RabbitMqConnection_BuildDefaultQueueProperty_ShouldAttachDlxAndDlkArguments()
    {
        var prop = RabbitMqConnection.BuildDefaultQueueProperty("NpOn.Saga", "Orders");
        Assert.Equal("NpOn.Saga", prop.ExchangeName);
        Assert.Equal("Orders", prop.QueueName);
        Assert.NotNull(prop.Argument);
        Assert.Contains(prop.Argument!, a => a.Property == ERabbitMqQueuePropertyArgument.DeadLetterExchange && Equals(a.Value, "NpOn.Saga.dlx"));
        Assert.Contains(prop.Argument!, a => a.Property == ERabbitMqQueuePropertyArgument.DeadLetterRoutingKey && Equals(a.Value, "NpOn.Saga.Orders.dlq"));
    }

    [Fact]
    public void F1_RabbitMqDeliveryContext_NestedScopesAndHeaderParsing_ShouldRestoreProperly()
    {
        var outerMeta = new RabbitMqDeliveryMetadata(
            MessageId: "msg-outer",
            EventType: "OuterEvt",
            BrokerHeaders: new Dictionary<string, object?>
            {
                ["x-entity-type"] = Encoding.UTF8.GetBytes("acc_srv_account"),
                ["x-pre-version"] = 5L
            },
            EventHeaders: new Dictionary<string, string>
            {
                ["x-entity-key"] = "key-outer"
            });

        var innerMeta = new RabbitMqDeliveryMetadata(
            MessageId: "msg-inner",
            EventType: "InnerEvt",
            BrokerHeaders: new Dictionary<string, object?>
            {
                ["x-post-version"] = "9"
            },
            EventHeaders: null);

        Assert.Null(RabbitMqDeliveryContext.Current);
        using (RabbitMqDeliveryContext.BeginScope(outerMeta))
        {
            Assert.Same(outerMeta, RabbitMqDeliveryContext.Current);
            Assert.Equal("acc_srv_account", outerMeta.TryGetHeaderString("x-entity-type"));
            Assert.Equal("key-outer", outerMeta.TryGetHeaderString("x-entity-key"));
            Assert.Equal(5L, outerMeta.TryGetHeaderInt64("x-pre-version"));
            Assert.Null(outerMeta.TryGetHeaderInt64("x-missing"));

            using (RabbitMqDeliveryContext.BeginScope(innerMeta))
            {
                Assert.Same(innerMeta, RabbitMqDeliveryContext.Current);
                Assert.Equal(9L, innerMeta.TryGetHeaderInt64("x-post-version"));
            }

            Assert.Same(outerMeta, RabbitMqDeliveryContext.Current);
        }
        Assert.Null(RabbitMqDeliveryContext.Current);
    }

    [Theory]
    [InlineData(EDb.ClickHouse)]
    [InlineData(EDb.Mssql)]
    [InlineData(EDb.MySql)]
    [InlineData(EDb.YugaBytePg)]
    public async Task F3_Drivers_ClosedPortExecute_ShouldNotMaskWithObjectDisposedException(EDb engine)
    {
        switch (engine)
        {
            case EDb.ClickHouse:
                await using (var ch = new ClickHouseDriver(new ClickHouseConnectOption().SetConnectionString("Host=127.0.0.1;Port=59991;User=default;Password=p;Database=d;")))
                {
                    var res = await ch.Execute(new NpOnDbCommand(EDb.ClickHouse, "SELECT 1"));
                    Assert.False(res.Status);
                }
                break;
            case EDb.Mssql:
                await using (var ms = new MssqlDriver(new MssqlConnectOption().SetConnectionString("Server=127.0.0.1,59992;Database=master;User Id=sa;Password=p;Connect Timeout=1;Encrypt=False;")))
                {
                    var res = await ms.Execute(new NpOnDbCommand(EDb.Mssql, "SELECT 1"));
                    Assert.False(res.Status);
                }
                break;
            case EDb.MySql:
                await using (var my = new MySqlDriver(new MySqlConnectOption().SetConnectionString("Server=127.0.0.1;Port=59993;Database=np_on_db;Uid=root;Pwd=root;ConnectionTimeout=1;")))
                {
                    var res = await my.Execute(new NpOnDbCommand(EDb.MySql, "SELECT 1"));
                    Assert.False(res.Status);
                }
                break;
            case EDb.YugaBytePg:
                await using (var yb = new YugaByteDriver(new YugaByteConnectOption().SetConnectionString("Host=127.0.0.1;Port=59994;Database=yb;Username=yb;Password=yb;Timeout=1;")))
                {
                    var res = await yb.Execute(new NpOnDbCommand(EDb.YugaBytePg, "SELECT 1"));
                    Assert.False(res.Status);
                }
                break;
        }
    }

    [Fact]
    public void F14_CommonApiResponse_UsesUtcServerTimeAndProtobufRoundTrip()
    {
        var resp = new CommonApiResponse<string> { Data = "ok" };
        resp.SetSuccess();
        Assert.True(DateTime.TryParse(resp.ServerTimeUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));

        using var ms = new MemoryStream();
        Serializer.Serialize(ms, resp);
        ms.Position = 0;
        var clone = Serializer.Deserialize<CommonApiResponse<string>>(ms);
        Assert.True(clone.Status);
        Assert.Equal("ok", clone.Data);
    }

    [Fact]
    public async Task F14_WrapperCacheStore_GetOrAddAsync_ShouldDeduplicateConcurrentFactoryCalls()
    {
        var store = new WrapperCacheStore<string, int>();
        int invocations = 0;

        var tasks = Enumerable.Range(0, 8).Select(_ =>
            store.GetOrAddAsync("shared-key", async _ =>
            {
                await Task.Delay(10);
                Interlocked.Increment(ref invocations);
                return 42;
            }));

        int[] results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(42, r));
        Assert.Equal(1, invocations);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-jwt")]
    [InlineData("a.b.c")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJmYWtlIn0.bad_sig")]
    public void F4_InterServiceTokenService_InvalidTokens_MustFailValidation(string malformedToken)
    {
        var svc = new InterServiceTokenService(TestS2SSecret);
        bool valid = svc.ValidateToken(malformedToken, out var principal);
        Assert.False(valid);
        Assert.Null(principal);
    }

    [Fact]
    public void F4_InterServiceTokenService_ValidServiceToken_RoundTripsClaims()
    {
        var svc = new InterServiceTokenService(TestS2SSecret);
        string token = svc.GenerateToken("NpOn.AccountService", "tx-42");
        Assert.True(svc.ValidateToken(token, out var principal));
        Assert.NotNull(principal);
        Assert.Contains(principal!.Claims, c => c.Value == "NpOn.AccountService");
    }

    [Theory]
    [InlineData("CREATE TABLE IF NOT EXISTS public.saga_outbox")]
    [InlineData("entity_type VARCHAR(128) NOT NULL")]
    [InlineData("key_hash BIGINT NOT NULL DEFAULT 0")]
    [InlineData("'PENDING_DLQ'")]
    [InlineData("CREATE TABLE IF NOT EXISTS public.saga_inbox_entity_state")]
    public void F5_SagaCoreMigrationSql_MustContainCanonicalSchemaContracts(string expectedClause)
    {
        string v3Root = LiveTestEndpoints.FindV3RepoRoot();
        string parent = Directory.GetParent(v3Root)?.FullName ?? v3Root;
        string sqlPath = Path.Combine(
            parent, "NpOn.Core.Infras", "src", "Saga", "NpOn.Saga.Postgres", "Migrations", "V001__saga_core.sql");
        Assert.True(File.Exists(sqlPath), $"Missing {sqlPath}");
        string ddl = File.ReadAllText(sqlPath);
        Assert.Contains(expectedClause, ddl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F8_SagaRuntimeAccessor_ConcurrentAsyncLocalScopes_ShouldNotLeakAcrossTasks()
    {
        var defaultCtx = new SagaRuntimeContext();
        var accessor = new SagaRuntimeAccessor(defaultCtx);

        var t1 = Task.Run(async () =>
        {
            var ctx1 = new SagaRuntimeContext();
            using (accessor.BeginScope(ctx1))
            {
                await Task.Delay(20);
                Assert.Same(ctx1, accessor.Current);
            }
            Assert.Same(defaultCtx, accessor.Current);
        });

        var t2 = Task.Run(async () =>
        {
            var ctx2 = new SagaRuntimeContext();
            using (accessor.BeginScope(ctx2))
            {
                await Task.Delay(20);
                Assert.Same(ctx2, accessor.Current);
            }
            Assert.Same(defaultCtx, accessor.Current);
        });

        await Task.WhenAll(t1, t2);
        Assert.Same(defaultCtx, accessor.Current);
    }

    [Fact]
    public void F8_AddNpOnSaga_FullFluentComposition_PassesDiValidation()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNpOnSaga(o => o.DefaultMaxOccRetries = 4)
            .UsePostgresOutbox()
            .UsePostgresInbox()
            .UseRabbitMqOutboxRelay(o => o.Enabled = false)
            .UsePostgresDeltaAudit(o => o.FlushIntervalMs = 50)
            .WithFieldPlugin<DummyFieldPlugin>();

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        Assert.NotNull(sp.GetRequiredService<ISagaRuntimeAccessor>());
        Assert.NotNull(sp.GetRequiredService<SagaAuditChannel>());
        Assert.NotNull(sp.GetRequiredService<IPostgresSagaInboxStore>());
    }

    [Fact]
    public async Task F16_DuckDbFactoryWrapper_WithSaga_FullOccInsertUpdateNoOpAndConflict_InProc()
    {
        var duck = new DuckDbFactoryWrapper("DataSource=:memory:", isUseCaching: false);
        await duck.ExecuteAsync("""
            CREATE TABLE f16_duck_wallet (
                id UUID PRIMARY KEY,
                version_id BIGINT NOT NULL,
                balance BIGINT NOT NULL
            );
            """, []);

        Guid walletId = IndexerMode.CreateGuidV7();
        var w1 = new DuckWalletDomain { Id = walletId, VersionId = 1, Balance = 100 };

        var ins = await duck.WithSaga().WithoutOutbox().MergeWithDeltaAudit([w1]).CommitOrThrowAsync();
        Assert.Equal(1, ins.InsertedCount);

        var upd = await duck.WithSaga().WithoutOutbox().TrackVersion<DuckWalletDomain>(walletId, 1).MergeWithDeltaAudit([w1 with { Balance = 250 }]).CommitOrThrowAsync();
        Assert.Equal(1, upd.UpdatedCount);

        var noOp = await duck.WithSaga().WithoutOutbox().TrackVersion<DuckWalletDomain>(walletId, 2).MergeWithDeltaAudit([w1 with { Balance = 250 }]).CommitOrThrowAsync();
        Assert.Equal(1, noOp.NoOpCount);

        await Assert.ThrowsAsync<SagaConcurrencyConflictException>(() =>
            duck.WithSaga().WithoutOutbox().TrackVersion<DuckWalletDomain>(walletId, 1).MergeWithDeltaAudit([w1 with { Balance = 999 }]).CommitOrThrowAsync());
    }

    [TableLoader("f16_duck_wallet")]
    [Saga(AutoOcc = true, EmitOutboxByDefault = false, EmitAuditByDefault = false)]
    private sealed record DuckWalletDomain : BaseDomain
    {
        public DuckWalletDomain() { }
        [Field("id")] [Pk("id")] public Guid Id { get; set; }
        [Field("version_id")] [SagaVersion("version_id")] public long VersionId { get; set; }
        [Field("balance")] public long Balance { get; set; }
    }

    private sealed class DummyFieldPlugin : ISagaFieldPlugin
    {
        public string PluginName => "Dummy";
        public bool CanHandle(SagaColumnDescriptor column) => false;
        public object? Transform(SagaColumnDescriptor column, object? rawValue) => rawValue;
    }
}
