using Common.Extensions.NpOn.BaseDbFactory.Saga;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.Saga;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Common.Extensions.NpOn.Saga.Metadata;
using Common.Extensions.NpOn.Saga.Plugins;
using Common.Extensions.NpOn.Saga.Runtime;
using Common.Extensions.NpOn.Saga.Inbox;
using Common.Extensions.NpOn.Saga.Ports;

namespace NpOn.Core.Tests;

public sealed class SagaFluentBuilderAndScopeTests
{
    private sealed class DummyMaskPlugin : ISagaFieldPlugin
    {
        public string PluginName => "Dummy";
        public bool CanHandle(SagaColumnDescriptor column) => false;
        public object? Transform(SagaColumnDescriptor column, object? rawValue) => rawValue;
    }

    [TableLoader("test_acc_entity")]
    [Saga(AutoOcc = false, EmitOutboxByDefault = true, EmitAuditByDefault = true)]
    private sealed record TestAccountDomain : BaseDomain
    {
        public TestAccountDomain()
        {
            Id = IndexerMode.CreateGuidV7();
        }

        [Field("id")]
        [Pk("id")]
        public Guid Id { get; set; }

        [Field("username")]
        public string UserName { get; set; } = string.Empty;

        [Field("password")]
        [SagaIgnore]
        public string Password { get; set; } = string.Empty;

        [Field("phone_number")]
        [SagaMask(ESagaMaskMode.KeepLast4)]
        public string? PhoneNumber { get; set; }
    }

    [TableLoader("test_acc_login")]
    [Saga(AutoOcc = false, EmitOutboxByDefault = false, EmitAuditByDefault = true)]
    private sealed record TestAccountLoginDomain : BaseDomain
    {
        [Field("id")]
        [Pk("id")]
        public Guid Id { get; set; }

        [Field("password")]
        [SagaIgnore]
        public string? Password { get; set; }

        [Field("token")]
        [SagaIgnore]
        public string? Token { get; set; }

        [Field("refresh_token")]
        [SagaIgnore]
        public string? RefreshToken { get; set; }

        [Field("phone_number")]
        [SagaMask(ESagaMaskMode.KeepLast4)]
        public string? PhoneNumber { get; set; }
    }

    [Fact]
    public void AddNpOnSaga_CoreFluentChain_ShouldPassValidateScopesAndValidateOnBuild()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);

        var builder = services.AddNpOnSaga(opt => opt.DefaultMaxOccRetries = 3)
            .WithFieldPlugin<DummyMaskPlugin>();
        builder.EnsureOutboxRelayWorkerRegistered(opt => opt.Enabled = false);
        builder.EnsureAuditFlushWorkerRegistered(opt => opt.FlushIntervalMs = 50);

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        Assert.NotNull(sp.GetRequiredService<ISagaRuntimeAccessor>());
        Assert.NotNull(sp.GetRequiredService<ISagaRuntimeContext>());
        Assert.NotNull(sp.GetRequiredService<SagaOptimisticConcurrencyExecutor>());
        Assert.NotNull(sp.GetRequiredService<SagaAuditChannel>());
        Assert.NotNull(sp.GetRequiredService<SagaOutboxRelayWorker>());
        Assert.NotNull(sp.GetRequiredService<SagaAuditFlushWorker>());
    }

    [Fact]
    public async Task SagaRuntimeAccessor_BeginScope_ShouldIsolateConcurrentAsyncContexts()
    {
        var accessor = new SagaRuntimeAccessor();
        using var ch1 = new SagaAuditChannel(100);
        using var ch2 = new SagaAuditChannel(100);
        var ctx1 = new SagaRuntimeContext(auditChannel: ch1);
        var ctx2 = new SagaRuntimeContext(auditChannel: ch2);

        var t1 = Task.Run(async () =>
        {
            using (accessor.BeginScope(ctx1))
            {
                await Task.Delay(25);
                Assert.Same(ch1, accessor.Current.AuditChannel);
            }
        });

        var t2 = Task.Run(async () =>
        {
            using (accessor.BeginScope(ctx2))
            {
                await Task.Delay(25);
                Assert.Same(ch2, accessor.Current.AuditChannel);
            }
        });

        await Task.WhenAll(t1, t2);
        Assert.NotSame(ch1, accessor.Current.AuditChannel);
        Assert.NotSame(ch2, accessor.Current.AuditChannel);
    }

    [Fact]
    public void BuildVersionBumpGuard_And_KeyHasher_ShouldUsePureClrCommandWith64BitHash()
    {
        var pk = IndexerMode.CreateGuidV7();
        var guard = SagaOptimisticConcurrencyExecutor.BuildVersionBumpGuard(
            entityType: "test_acc_entity",
            table: "public.test_acc_entity",
            pkColumn: "id",
            pkValue: pk,
            expectedVersion: 4,
            engine: EDb.Postgres);

        var cmd = Assert.IsAssignableFrom<INpOnDbCommand>(guard.Command);
        Assert.Equal(EDb.Postgres, cmd.DataBaseType);
        Assert.Contains("UPDATE public.test_acc_entity", cmd.CommandText, StringComparison.Ordinal);
        Assert.Contains(SagaOptimisticConcurrencyExecutor.OccConflictSentinel, cmd.CommandText, StringComparison.Ordinal);
        Assert.NotNull(cmd.Parameters);
        Assert.Equal(2, cmd.Parameters!.Count);

        long h1 = SagaKeyHasher.Hash64("acc_srv_account:123".AsSpan());
        long h2 = SagaAdapterHelpers.Hash64("acc_srv_account:123".AsSpan());
        Assert.Equal(h1, h2);
    }

    [Fact]
    public void SagaAuditChannel_Complete_ShouldMarkIsCompletedTrue()
    {
        using var channel = new SagaAuditChannel(10);
        Assert.False(channel.IsCompleted);
        channel.Complete();
        Assert.True(channel.IsCompleted);
        Assert.False(channel.TryWrite(new SagaAuditBatch([])));
    }

    [Fact]
    public void EErrorCode_And_SagaOutboxEnums_ShouldMatchBlueprintContractWithout503Collision()
    {
        Assert.Equal(409, (int)EErrorCode.ConcurrencyConflict);
        Assert.Equal(516, (int)EErrorCode.BrokerUnavailable);
        Assert.Equal((int)EErrorCode.GrpcUnavailable, (int)EErrorCode.BrokerUnavailable);
        Assert.NotEqual((int)EErrorCode.NotExistExceptions, (int)EErrorCode.BrokerUnavailable);
        Assert.Equal(531, (int)EErrorCode.OutboxStaleClaimRecovered);
        Assert.Equal(532, (int)EErrorCode.OutboxRelayMaxRetriesExceeded);
        Assert.Equal(533, (int)EErrorCode.ReconciliationDivergence);
        Assert.Equal(534, (int)EErrorCode.AuditSinkPartialFailure);
        Assert.Equal(535, (int)EErrorCode.InboxCausalityGapDeadLetter);
        Assert.Equal(536, (int)EErrorCode.OutboxRelayTransientFailure);

        EErrorCode[] sagaCodes =
        [
            EErrorCode.ConcurrencyConflict,
            EErrorCode.BrokerUnavailable,
            EErrorCode.OutboxStaleClaimRecovered,
            EErrorCode.OutboxRelayMaxRetriesExceeded,
            EErrorCode.ReconciliationDivergence,
            EErrorCode.AuditSinkPartialFailure,
            EErrorCode.InboxCausalityGapDeadLetter,
            EErrorCode.OutboxRelayTransientFailure
        ];

        foreach (var code in sagaCodes)
        {
            Assert.False(string.IsNullOrWhiteSpace(code.GetDisplayName()), $"Missing DisplayName on {code}");
        }

        Assert.Equal("NEW", ESagaOutboxStatus.New.ToDbStatus());
        Assert.Equal("PROCESSING", ESagaOutboxStatus.Processing.ToDbStatus());
        Assert.Equal("PUBLISHED", ESagaOutboxStatus.Published.ToDbStatus());
        Assert.Equal("FAILED", ESagaOutboxStatus.Failed.ToDbStatus());
        Assert.Equal("PENDING_DLQ", ESagaOutboxStatus.PendingDlq.ToDbStatus());
        Assert.Equal("DEAD_LETTER", ESagaOutboxStatus.DeadLetter.ToDbStatus());

        Assert.Equal("UNRESOLVED", ESagaDeadLetterStatus.Unresolved.ToDbStatus());
        Assert.Equal("RESOLVED", ESagaDeadLetterStatus.Resolved.ToDbStatus());
        Assert.Equal("REPLAYED", ESagaDeadLetterStatus.Replayed.ToDbStatus());
        Assert.Equal("IGNORED", ESagaDeadLetterStatus.Ignored.ToDbStatus());
    }

    [Fact]
    public void LocalSagaDomains_ShouldHaveMetadataMaskIgnoreAndUuidV7Id()
    {
        var accMeta = CompiledSagaMetadata.Resolve<TestAccountDomain>();
        Assert.True(accMeta.IsSagaEnabled);
        Assert.False(accMeta.AutoOcc);
        Assert.False(accMeta.HasVersionMember);
        Assert.True(accMeta.ColumnsByName["password"].IsIgnored);
        Assert.Equal(ESagaMaskMode.KeepLast4, accMeta.ColumnsByName["phone_number"].MaskMode);

        var loginMeta = CompiledSagaMetadata.Resolve<TestAccountLoginDomain>();
        Assert.True(loginMeta.IsSagaEnabled);
        Assert.False(loginMeta.AutoOcc);
        Assert.True(loginMeta.ColumnsByName["password"].IsIgnored);
        Assert.True(loginMeta.ColumnsByName["token"].IsIgnored);
        Assert.True(loginMeta.ColumnsByName["refresh_token"].IsIgnored);
        Assert.Equal(ESagaMaskMode.KeepLast4, loginMeta.ColumnsByName["phone_number"].MaskMode);

        var entity = new TestAccountDomain
        {
            UserName = "m2user",
            Password = "secret",
            PhoneNumber = "0901234567"
        };
        Assert.NotEqual(Guid.Empty, entity.Id);
        Assert.Equal(7, entity.Id.Version);
    }

    [Theory]
    [InlineData(true, "custom_ch_audit")]
    [InlineData(false, "analytics.custom_ch_audit")]
    public void EnsureAuditFlushWorkerRegistered_ShouldPropagateOptionsRegardlessOfConfigureOrder(
        bool setIntervalFirst,
        string customTableName)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);

        var builder = services.AddNpOnSaga();
        if (setIntervalFirst)
        {
            builder.EnsureAuditFlushWorkerRegistered(opt => opt.FlushIntervalMs = 25);
            builder.EnsureAuditFlushWorkerRegistered(opt =>
            {
                opt.EnableClickHouseArchival = true;
                opt.ClickHouseFailOpen = false;
                opt.ClickHouseAuditTableName = customTableName;
            });
        }
        else
        {
            builder.EnsureAuditFlushWorkerRegistered(opt =>
            {
                opt.EnableClickHouseArchival = true;
                opt.ClickHouseFailOpen = false;
                opt.ClickHouseAuditTableName = customTableName;
            });
            builder.EnsureAuditFlushWorkerRegistered(opt => opt.FlushIntervalMs = 25);
        }

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var flushOptions = sp.GetRequiredService<SagaAuditFlushOptions>();
        Assert.True(flushOptions.EnableClickHouseArchival);
        Assert.False(flushOptions.ClickHouseFailOpen);
        Assert.Equal(customTableName, flushOptions.ClickHouseAuditTableName);
        Assert.Equal("public.saga_entity_audit", flushOptions.AuditTableName);
        Assert.Equal(25, flushOptions.FlushIntervalMs);
        Assert.NotNull(sp.GetRequiredService<SagaAuditFlushWorker>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("saga_entity_audit; DROP TABLE system_log--")]
    [InlineData("db.schema.table")]
    public void SagaAuditFlushWorker_InvalidAuditTableName_ShouldThrowArgumentException(string invalidTableName)
    {
        using var channel = new SagaAuditChannel(10);
        var options = new SagaAuditFlushOptions { AuditTableName = invalidTableName };

        Assert.Throws<ArgumentException>(() => new SagaAuditFlushWorker(channel, [], options));
    }
}
