using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.ServiceModel;
using System.Text.Json;
using Common.Extensions.NpOn.BaseDbFactory.Broadcasts;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Options;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.Security.EdgeSync;
using NpOn.Security.EdgeSync.Services;
using NpOn.Security.Grpc;
using NpOn.Security.Grpc.Interceptors;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using RabbitMQ.Client;
using StackExchange.Redis;
using Common.Extensions.NpOn.Saga.Plugins;
using Common.Extensions.NpOn.Saga.Ports;
using Common.Extensions.NpOn.Saga.Runtime;
using NpOn.Data.Postgres;
using NpOn.Data.Redis;
using NpOn.Data.Redis.Results;
using AccountHostingApp = MicroServices.Account.Service.NpOn.AccountService.Services.HostingApp;

namespace NpOn.Integration.Tests.Acceptance;

/// <summary>
/// Black-box acceptance tests verifying V3 remediation criteria:
/// 1. EdgeAuthOutboxPublisher DI convergence with SagaOutboxRelayWorker &amp; idempotent V001__saga_core.sql HostingApp path.
/// 2. Full permission_exception lifecycle (self-heal, non-deletion, surviving overrides, monotonic perm_ver, cold-start fallback, L1 FrozenDictionary, 401+WWW-Authenticate, OrdinalIgnoreCase, no 4-arg fail-open).
/// 3. GrpcPermissionAuthorizationInterceptor end-to-end policies.
/// 4. Sorted content-hash permission catalog sync determinism.
/// </summary>
public sealed class RemediationAcceptanceTests
{
    private const string TestIssuer = "https://sso.npon.local";
    private const string TestAudience = "npon-api";
    private static readonly JsonWebTokenHandler JwtHandler = new() { MapInboundClaims = false };

    // =========================================================================
    // Criterion 1: EdgeAuthOutboxPublisher DI Convergence & HostingApp DDL
    // =========================================================================

    [Fact]
    public async Task C1_EdgeAuthOutboxPublisher_ConvergesWithSagaOutboxRelayWorker_AndPublishesAllEventTypes()
    {
        var outboxStore = new AcceptanceOutboxStore();
        var transport = new NoOpRelayTransport();
        var fakeRmq = new FakeRabbitMqConnection();

        Guid accId = IndexerMode.CreateGuidV7();
        outboxStore.Enqueue(new SagaOutboxRecord
        {
            OutboxId = 1,
            SagaId = IndexerMode.CreateGuidV7(),
            EntityType = "account",
            EntityKey = "sid-1",
            KeyHash = 1,
            EventType = nameof(SessionRevokedEvent),
            PayloadJson = JsonMode.ToJson(new SessionRevokedEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = accId,
                SessionId = "sid-1",
                JwtId = "jti-1",
                ExpiresUtc = DateTime.UtcNow.AddMinutes(30),
                OccurredUtc = DateTime.UtcNow
            })
        });
        outboxStore.Enqueue(new SagaOutboxRecord
        {
            OutboxId = 2,
            SagaId = IndexerMode.CreateGuidV7(),
            EntityType = "account",
            EntityKey = accId.ToString("D"),
            KeyHash = 2,
            EventType = nameof(AccountDisabledEvent),
            PayloadJson = JsonMode.ToJson(new AccountDisabledEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = accId,
                Status = EAccountStatus.Locked,
                IsDisabled = true,
                OccurredUtc = DateTime.UtcNow
            })
        });
        outboxStore.Enqueue(new SagaOutboxRecord
        {
            OutboxId = 3,
            SagaId = IndexerMode.CreateGuidV7(),
            EntityType = "account",
            EntityKey = accId.ToString("D"),
            KeyHash = 3,
            EventType = nameof(PermissionUpdatedEvent),
            PayloadJson = JsonMode.ToJson(new PermissionUpdatedEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = accId,
                PermissionVersion = 77,
                CatalogVersion = 10,
                PermissionOverrides = new Dictionary<string, bool> { ["NpOn.SSO.Account.Restricted"] = true },
                IsCatalogBump = false,
                IsFullAccountOverrideMap = true,
                OccurredUtc = DateTime.UtcNow
            })
        });

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IRabbitMqConnection>(fakeRmq);
        services.AddSingleton<ISagaOutboxStore>(outboxStore);
        services.AddSingleton<ISagaOutboxTransport>(transport);

        // Mirror AccountService/Program.cs registration order
        services.AddNpOnSaga(opt => opt.DefaultMaxOccRetries = 3)
            .UseRabbitMqOutboxRelay(opt =>
            {
                opt.Enabled = true;
                opt.PollIntervalMs = 25;
                opt.MaxRetryCount = 25;
                opt.ExchangeName = "NpOn.V3.AccountService.Saga";
            });

        services.AddOptions<SagaOutboxRelayOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
                EdgeAuthOutboxPublisher.RegisterEdgeAuthPublishers(
                    opts,
                    sp.GetService<IRabbitMqConnection>()));

        await using ServiceProvider sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        SagaOutboxRelayOptions directOpts = sp.GetRequiredService<SagaOutboxRelayOptions>();
        IOptions<SagaOutboxRelayOptions> wrappedOpts = sp.GetRequiredService<IOptions<SagaOutboxRelayOptions>>();
        Assert.Same(directOpts, wrappedOpts.Value);
        Assert.Equal(25, directOpts.MaxRetryCount);

        SagaOutboxRelayWorker worker = sp.GetServices<IHostedService>()
            .OfType<SagaOutboxRelayWorker>()
            .Single();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(cts.Token);
        await outboxStore.WaitUntilAllPublishedAsync(3, cts.Token);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal([1L, 2L, 3L], outboxStore.PublishedIds.OrderBy(static x => x).ToArray());
        Assert.Equal(3, fakeRmq.ChannelProxy.PublishedMessages.Count);
        Assert.All(fakeRmq.ChannelProxy.PublishedMessages,
            m => Assert.Equal(AccountShareConstants.EdgeAuthInvalidationExchange, m.Exchange));
        Assert.Equal(1, fakeRmq.ChannelProxy.ExchangeDeclareCount);

        EdgeAuthInvalidationEvent[] events = fakeRmq.ChannelProxy.PublishedMessages
            .Select(m => JsonSerializer.Deserialize<EdgeAuthInvalidationEvent>(m.Body)!)
            .ToArray();
        Assert.Contains(events, e => e.EventType == EdgeAuthInvalidationType.SessionRevoked && e.SessionId == "sid-1");
        Assert.Contains(events, e => e.EventType == EdgeAuthInvalidationType.AccountDisabled && e.IsDisabled == true);
        Assert.Contains(events, e => e.EventType == EdgeAuthInvalidationType.PermissionUpdated && e.PermissionVersion == 77 && e.IsFullAccountOverrideMap);

        // Reconnect clears cached exchange declaration and re-declares on next publish
        await fakeRmq.TriggerReconnectAsync();
        outboxStore.Enqueue(new SagaOutboxRecord
        {
            OutboxId = 4,
            SagaId = IndexerMode.CreateGuidV7(),
            EntityType = "account",
            EntityKey = "catalog",
            KeyHash = 4,
            EventType = nameof(PermissionUpdatedEvent),
            PayloadJson = JsonMode.ToJson(new PermissionUpdatedEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                PermissionVersion = 78,
                CatalogVersion = 78,
                IsCatalogBump = true,
                OccurredUtc = DateTime.UtcNow
            })
        });

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(cts2.Token);
        await outboxStore.WaitUntilAllPublishedAsync(4, cts2.Token);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(2, fakeRmq.ChannelProxy.ExchangeDeclareCount);
        EdgeAuthInvalidationEvent catalogEv = JsonSerializer.Deserialize<EdgeAuthInvalidationEvent>(
            fakeRmq.ChannelProxy.PublishedMessages.Last().Body)!;
        Assert.Equal(EdgeAuthInvalidationType.CatalogBumped, catalogEv.EventType);
        Assert.Equal(78, catalogEv.CatalogVersion);
    }

    [Fact]
    public async Task C1_AccountHostingApp_ExecutesV001SagaCoreIdempotentlyAcrossRestarts()
    {
        string sagaPath = Path.Combine(AppContext.BaseDirectory, "Migrations", "V001__saga_core.sql");
        Assert.True(File.Exists(sagaPath), $"Expected packaged V001__saga_core.sql at '{sagaPath}'.");
        string sagaSql = await File.ReadAllTextAsync(sagaPath);
        Assert.Contains("CREATE TABLE IF NOT EXISTS", sagaSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("saga_outbox", sagaSql, StringComparison.OrdinalIgnoreCase);

        var recordingPg = new RecordingPostgresFactoryWrapper();
        var bootstrapState = new AccountSchemaBootstrapState();
        var services = new ServiceCollection();
        services.AddSingleton<IPostgresFactoryWrapper>(recordingPg);
        await using ServiceProvider sp = services.BuildServiceProvider();

        var hostingApp = new AccountHostingApp(
            NullLogger<AccountHostingApp>.Instance,
            sp.GetRequiredService<IServiceScopeFactory>(),
            bootstrapState);

        // Execute twice to verify idempotent restart path under pg_advisory_xact_lock
        await hostingApp.StartAsync(CancellationToken.None);
        Assert.True(bootstrapState.IsReady);
        await hostingApp.StopAsync(CancellationToken.None);

        await hostingApp.StartAsync(CancellationToken.None);
        Assert.True(bootstrapState.IsReady);
        await hostingApp.StopAsync(CancellationToken.None);

        Assert.Equal(2, recordingPg.ExecutedCommands.Count);
        foreach (NpOnDbExecuteCommand cmd in recordingPg.ExecutedCommands)
        {
            Assert.Contains("BEGIN;", cmd.CommandText, StringComparison.Ordinal);
            Assert.Contains("SELECT pg_advisory_xact_lock(7031001001);", cmd.CommandText, StringComparison.Ordinal);
            Assert.Contains("acc_srv_account", cmd.CommandText, StringComparison.Ordinal);
            Assert.Contains("saga_outbox", cmd.CommandText, StringComparison.Ordinal);
            Assert.Contains("COMMIT;", cmd.CommandText, StringComparison.Ordinal);
        }
    }

    // =========================================================================
    // Criterion 2: Full permission_exception Flow
    // =========================================================================

    [Fact]
    public async Task C2_ChangePermissionAccount_And_ChangeAccountPassword_PreserveCache_BumpMonotonicVersion_AndUseOrdinalIgnoreCase()
    {
        var store = new InMemoryPermStore();
        Guid acc1 = IndexerMode.CreateGuidV7();
        Guid acc2 = IndexerMode.CreateGuidV7();
        string acc1Str = acc1.ToString("D");
        string acc2Str = acc2.ToString("D");

        store.Accounts[acc1Str] = new AccountRModel
        {
            Id = acc1,
            UserName = "many_user_1",
            Password = PasswordSecurityMode.HashPassword("Strong@123!"),
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };
        store.Accounts[acc2Str] = new AccountRModel
        {
            Id = acc2,
            UserName = "many_user_2",
            Password = PasswordSecurityMode.HashPassword("Strong@123!"),
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };

        store.Controllers["NpOn.SSO.Account.Restricted"] = new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.SSO",
            Code = "NpOn.SSO.Account.Restricted",
            Permission = EPermission.Administrator
        };
        store.Controllers["NpOn.SSO.AccountInfo.GetAccountInfo"] = new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.SSO",
            Code = "NpOn.SSO.AccountInfo.GetAccountInfo",
            Permission = EPermission.User | EPermission.Administrator
        };

        // Existing override for acc1 that MUST survive when ChangePermissionAccount touches a different controller
        store.Exceptions[acc1Str] =
        [
            new AccountPermissionExceptionRModel
            {
                AccountId = acc1,
                ControllerCode = "NpOn.SSO.AccountInfo.GetAccountInfo",
                AccessPermission = EPermissionAccessController.Disable
            }
        ];

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var capturing = new CapturingSagaStrategy(store);
        var runtimeCtx = new SagaRuntimeContext(null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);
        var pg = new InMemoryPostgresFactoryWrapper();
        var authAdapter = new InMemoryAuthAdapter(store);
        var permAdapter = new InMemoryPermAdapter(store);

        var permSvc = new AccountPermissionService(
            authAdapter,
            permAdapter,
            redisRepo,
            new InMemoryGroupAdapter(),
            pg,
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        // 1. AddOrChangeManyAccountPermissionException (ChangePermissionAccount) using mixed-case ControllerCode (OrdinalIgnoreCase)
        CommonResponse<bool> manyRes = await permSvc.AddOrChangeManyAccountPermissionException(
            new AccountPermissionExceptionAddOrChangeManyCommand
            {
                AccountIds = [acc2, acc1],
                ControllerComponents =
                [
                    new AccountPermissionExceptionAddOrChangeManyControllerCodeCommand
                    {
                        ControllerCode = "npon.sso.account.restricted",
                        AccessPermission = EPermissionAccessController.Enable
                    }
                ]
            });

        Assert.True(manyRes.Status, manyRes.Message);
        Assert.True(manyRes.Data);

        // Cache MUST NOT be deleted for either account
        AccountPermissionExceptionCacheState? acc1State1 = await redisRepo.GetAccountPermissionState(acc1Str);
        AccountPermissionExceptionCacheState? acc2State1 = await redisRepo.GetAccountPermissionState(acc2Str);
        Assert.NotNull(acc1State1);
        Assert.NotNull(acc2State1);

        // PermissionUpdatedEvent for acc1 carries FULL surviving overrides (both Disable on GetAccountInfo and Enable on Restricted)
        PermissionUpdatedEvent[] permEvents1 = capturing.OutboxEvents
            .Where(e => e.EventType == nameof(PermissionUpdatedEvent))
            .Select(e => JsonMode.FromJson<PermissionUpdatedEvent>(e.PayloadJson)!)
            .ToArray();
        PermissionUpdatedEvent acc1Ev1 = Assert.Single(permEvents1, e => e.AccountId == acc1);
        Assert.True(acc1Ev1.IsFullAccountOverrideMap);
        var ovrMap1 = new Dictionary<string, bool>(acc1Ev1.PermissionOverrides!, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, ovrMap1.Count);
        Assert.True(ovrMap1["NPON.SSO.ACCOUNT.RESTRICTED"]);
        Assert.False(ovrMap1["NPON.SSO.ACCOUNTINFO.GETACCOUNTINFO"]);

        // 2. Subsequent single mutation bumps per-account PermissionVersion monotonically
        long v1 = acc1Ev1.PermissionVersion;
        CommonResponse<bool> singleRes = await permSvc.AddOrChangeAccountPermissionException(
        [
            new AccountPermissionExceptionAddOrChangeCommand
            {
                AccountId = acc1,
                ControllerCode = "npon.sso.accountinfo.getaccountinfo",
                AccessPermission = EPermissionAccessController.Enable // redundant for User -> deleted
            }
        ]);
        Assert.True(singleRes.Status, singleRes.Message);

        PermissionUpdatedEvent acc1Ev2 = capturing.OutboxEvents
            .Where(e => e.EventType == nameof(PermissionUpdatedEvent))
            .Select(e => JsonMode.FromJson<PermissionUpdatedEvent>(e.PayloadJson)!)
            .Last(e => e.AccountId == acc1);
        long v2 = acc1Ev2.PermissionVersion;
        Assert.True(v2 > v1, $"Expected monotonic bump v2 ({v2}) > v1 ({v1}).");
        // Deleted redundant override must be absent from surviving full override map
        var ovrMap2 = new Dictionary<string, bool>(acc1Ev2.PermissionOverrides!, StringComparer.OrdinalIgnoreCase);
        Assert.Single(ovrMap2);
        Assert.True(ovrMap2["NpOn.SSO.Account.Restricted"]);

        // 3. Login & RefreshToken mint JWTs with perm_ver >= monotonic AccountPermissionVersion
        var jwtOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = TestIssuer,
            Audience = TestAudience,
            AllowEphemeralDevKey = true
        };
        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(jwtOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var authSvc = new AuthenticationService(
            pg,
            authAdapter,
            permSvc,
            redisRepo,
            issuer,
            Options.Create(jwtOpts),
            NullLogger<AuthenticationService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        CommonResponse<AccountLoginRModel> loginRes = await authSvc.Login(new AccountLoginQuery
        {
            UserName = "many_user_1",
            Password = "Strong@123!",
            AuthType = EAuthentication.WebApp,
            ClientId = "acceptance-test"
        });
        Assert.True(loginRes.Status, loginRes.Message);
        JsonWebToken loginJwt = JwtHandler.ReadJsonWebToken(loginRes.Data!.Token);
        long loginPermVer = long.Parse(loginJwt.GetClaim(SecurityClaimConstants.PermissionVersionClaim).Value, CultureInfo.InvariantCulture);
        Assert.True(loginPermVer >= v2);

        // 4. ChangeAccountPassword revokes active sessions AND preserves (heals) Redis permission cache instead of deleting it
        CommonResponse<bool> pwRes = await authSvc.ChangeAccountPassword(new AccountChangePasswordCommand
        {
            AccountId = acc1,
            NewPassword = "EvenStronger@456!"
        });
        Assert.True(pwRes.Status, pwRes.Message);
        Assert.True(await redisRepo.IsSessionRevoked(loginRes.Data.SessionId));

        AccountPermissionExceptionCacheState? stateAfterPw = await redisRepo.GetAccountPermissionState(acc1Str);
        Assert.NotNull(stateAfterPw);
        Assert.True(stateAfterPw!.PermissionVersion >= v2);
        Assert.Single(stateAfterPw.Exceptions);
    }

    [Fact]
    public async Task C2_AccountAuthSnapshotStore_ColdStartFallbackWhenRedisDown_AndMergesZeroOverrideAccountVersion()
    {
        var store = new InMemoryPermStore();
        Guid accWithVersionOnly = IndexerMode.CreateGuidV7();
        Guid disabledAcc = IndexerMode.CreateGuidV7();
        string accStr = accWithVersionOnly.ToString("D");

        store.Accounts[accStr] = new AccountRModel
        {
            Id = accWithVersionOnly,
            UserName = "ver_only",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };
        store.Accounts[disabledAcc.ToString("D")] = new AccountRModel
        {
            Id = disabledAcc,
            UserName = "locked_u",
            Status = EAccountStatus.Locked,
            Permission = EPermission.User
        };
        store.Exceptions[accStr] =
        [
            new AccountPermissionExceptionRModel
            {
                AccountId = accWithVersionOnly,
                ControllerCode = "NpOn.SSO.Account.Restricted",
                AccessPermission = EPermissionAccessController.Enable
            }
        ];

        // 1. Redis completely unreachable/throwing -> falls back to PG cleanly without throwing
        var downRedisRepo = new AccountTokenAndPermissionRedisRepository(new ThrowingRedisFactoryWrapper());
        var downStore = new AccountAuthSnapshotStore(
            downRedisRepo,
            new InMemoryPermAdapter(store),
            new InMemoryAuthAdapter(store),
            NullLogger<AccountAuthSnapshotStore>.Instance);

        EdgeAuthSnapshotRModel fallbackSnap = await downStore.GetSnapshotAsync();
        Assert.Contains(disabledAcc.ToString("D"), fallbackSnap.DisabledAccountIds);
        EdgeAuthPermissionOverrideRModel ovr = Assert.Single(fallbackSnap.PermissionOverrides);
        Assert.Equal(accStr, ovr.AccountId);
        Assert.True(ovr.Overrides["NpOn.SSO.Account.Restricted"]);

        // 2. Account with 0 overrides but bumped AccountPermissionVersion still appears in BuildEdgeAuthSnapshotAsync
        var inMemRedisRepo = new AccountTokenAndPermissionRedisRepository();
        long bumpedVer = await inMemRedisRepo.BumpAccountPermissionVersionAsync(accStr);
        EdgeAuthSnapshotRModel snapWithZeroOverrideAccount = await inMemRedisRepo.BuildEdgeAuthSnapshotAsync();
        EdgeAuthPermissionOverrideRModel versionOnlyEntry = Assert.Single(
            snapWithZeroOverrideAccount.PermissionOverrides,
            o => string.Equals(o.AccountId, accStr, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(bumpedVer, versionOnlyEntry.PermissionVersion);
        Assert.Empty(versionOnlyEntry.Overrides);
    }

    [Fact]
    public async Task C2_L1FrozenDictionary_Watermark_OutOfOrder_StalePermVer401_AndNoFourArgFailOpenOverload()
    {
        // SemVer 3.0.0 compat shim check: if 4-arg IsAuthorizedAsync exists on IEdgePermissionEvaluator,
        // it MUST be [Obsolete] and strictly fail-closed (never fail-open), and concrete evaluator must not expose a fail-open 4-arg method.
        MethodInfo? legacyShim = typeof(IEdgePermissionEvaluator).GetMethod(
            nameof(IEdgePermissionEvaluator.IsAuthorizedAsync),
            [typeof(string), typeof(string), typeof(long), typeof(CancellationToken)]);
        if (legacyShim is not null)
        {
            Assert.NotNull(legacyShim.GetCustomAttribute<ObsoleteAttribute>());
            IEdgePermissionEvaluator compatEval = new FailClosedEdgePermissionEvaluator();
            await compatEval.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });
#pragma warning disable CS0618
            Assert.False(await compatEval.IsAuthorizedAsync("any-user", "any.route", 1L, CancellationToken.None));
#pragma warning restore CS0618
        }
        Assert.Null(typeof(FailClosedEdgePermissionEvaluator).GetMethod(
            nameof(IEdgePermissionEvaluator.IsAuthorizedAsync),
            [typeof(string), typeof(string), typeof(long), typeof(CancellationToken)]));

        (ECDsaSecurityKey privKey, JsonWebKey pubJwk) = CreateEs256Key("c2-kid");
        var edgeOpts = Options.Create(new EdgeSecurityOptions
        {
            Issuer = TestIssuer,
            Audience = TestAudience,
            FailClosedOnStoreOutage = true,
            MaxStaleWindowSeconds = 120
        });

        using var jwksProvider = new JwksKeyProvider(null, new EmptyHttpClientFactory(), NullLogger<JwksKeyProvider>.Instance);
        jwksProvider.UpdateKeys([pubJwk]);

        var revocationCache = new InMemoryTokenRevocationCache(edgeOpts);
        var evaluator = new FailClosedEdgePermissionEvaluator();

        DateTime t0 = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 10,
            SnapshotSequence = 100,
            GeneratedUtc = t0
        });
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 10,
            SnapshotSequence = 100,
            GeneratedUtc = t0,
            PermissionOverrides =
            [
                new AccountPermissionSnapshotItem
                {
                    AccountId = "acc-c2",
                    PermissionVersion = 12,
                    Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["NpOn.SSO.Account.Restricted"] = true
                    }
                }
            ]
        });

        // Out-of-order snapshot (seq 50 < 100) MUST NOT overwrite L1
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 1,
            SnapshotSequence = 50,
            GeneratedUtc = t0.AddMinutes(-5),
            PermissionOverrides = []
        });
        // Out-of-order InvalidateAccountAsync (v11 < v12) MUST NOT overwrite L1
        await evaluator.InvalidateAccountAsync("acc-c2", 11, new Dictionary<string, bool> { ["NpOn.SSO.Account.Restricted"] = false }, t0.AddMinutes(5), isFullAccountOverrideMap: true);

        // OrdinalIgnoreCase override check passes with v12
        Assert.True(await evaluator.IsAuthorizedAsync("acc-c2", 0, 0, "NPON.SSO.ACCOUNT.RESTRICTED", tokenPermissionVersion: 12));

        // Stale perm_ver=11 returns 401 + WWW-Authenticate on BOTH non-controller route and [PermissionController] route
        string staleJwt = MintJwt(privKey, sub: "acc-c2", perm: (long)EPermission.Administrator, permVer: 11);

        var tokenMiddleware = new TokenValidationMiddleware(_ => Task.CompletedTask, revocationCache, edgeOpts, evaluator);
        var nonControllerCtx = new DefaultHttpContext();
        nonControllerCtx.Request.Path = "/api/Account/Logout";
        nonControllerCtx.Request.Headers.Authorization = $"Bearer {staleJwt}";
        await tokenMiddleware.InvokeAsync(nonControllerCtx, new ContextService(NullLogger<ContextService>.Instance, new HttpContextAccessor { HttpContext = nonControllerCtx }, jwksProvider, edgeOpts));
        Assert.Equal(StatusCodes.Status401Unauthorized, nonControllerCtx.Response.StatusCode);
        Assert.Equal(TokenValidationMiddleware.StalePermissionVersionWwwAuthenticate, nonControllerCtx.Response.Headers[HeaderNames.WWWAuthenticate].ToString());

        var permMiddleware = new PermissionValidationMiddleware(_ => Task.CompletedTask, evaluator);
        var controllerCtx = new DefaultHttpContext();
        controllerCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(SecurityClaimConstants.SubClaim, "acc-c2"),
            new Claim(SecurityClaimConstants.PermissionBitmaskClaim, ((long)EPermission.Administrator).ToString()),
            new Claim(SecurityClaimConstants.PermissionVersionClaim, "11")
        ], "Bearer"));
        controllerCtx.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(
                new PermissionControllerAttribute(EPermission.Administrator),
                new PermissionRequiredAttribute("Manage")),
            "ProtectedAction"));
        await permMiddleware.InvokeAsync(controllerCtx, new ContextService(NullLogger<ContextService>.Instance, new HttpContextAccessor { HttpContext = controllerCtx }, jwksProvider, edgeOpts));
        Assert.Equal(StatusCodes.Status401Unauthorized, controllerCtx.Response.StatusCode);
        Assert.Equal(TokenValidationMiddleware.StalePermissionVersionWwwAuthenticate, controllerCtx.Response.Headers[HeaderNames.WWWAuthenticate].ToString());
    }

    // =========================================================================
    // Criterion 3: GrpcPermissionAuthorizationInterceptor End-to-End
    // =========================================================================

    [ServiceContract]
    public interface IAcceptanceGrpcService
    {
        [OperationContract]
        Task<CommonResponse<string>> Ping();

        [OperationContract]
        Task<CommonResponse<string>> InternalOperation();

        [OperationContract]
        Task<CommonResponse<string>> RestrictedAdminOp();
    }

    public sealed class AcceptanceGrpcService : IAcceptanceGrpcService
    {
        [AllowAnonymous]
        public Task<CommonResponse<string>> Ping()
        {
            var r = new CommonResponse<string> { Data = "pong" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        [InterServiceOnly]
        public Task<CommonResponse<string>> InternalOperation()
        {
            var r = new CommonResponse<string> { Data = "internal-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        [PermissionController((long)EPermission.Administrator)]
        [PermissionRequired("AdminManage", (long)EPermission.Administrator)]
        public Task<CommonResponse<string>> RestrictedAdminOp()
        {
            var r = new CommonResponse<string> { Data = "admin-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }
    }

    [Fact]
    public async Task C3_GrpcPermissionAuthorizationInterceptor_EndToEnd_EnforcesAllPoliciesIncludingOverridesAndStoreOutage()
    {
        (ECDsaSecurityKey privKey, JsonWebKey pubJwk) = CreateEs256Key("c3-kid");
        var tokenService = new InterServiceTokenService("Acceptance-Grpc-Secret-Key-At-Least-32-Chars!");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2));
        builder.Services.AddNpOnGrpc(o => o.EnableUnencrypted = true);
        builder.Services.AddSingleton<IInterServiceTokenService>(tokenService);
        builder.Services.AddNpOnGrpcAuthorization(configure: o =>
        {
            o.Issuer = TestIssuer;
            o.Audience = TestAudience;
            o.FailClosedOnStoreOutage = true;
            o.MaxRevokedEntries = 100;
        });

        await using WebApplication app = builder.Build();
        app.Services.GetRequiredService<IJwksKeyProvider>().UpdateKeys([pubJwk]);
        ITokenRevocationCache revocationCache = app.Services.GetRequiredService<ITokenRevocationCache>();
        IEdgePermissionEvaluator evaluator = app.Services.GetRequiredService<IEdgePermissionEvaluator>();

        app.UseRouting();
        app.UseGrpcServerAuth(requireAuth: true, authMode: EInterServiceAuthMode.Jwt, protectAllNonAnonymousEndpoints: true);
        app.MapGrpcService<AcceptanceGrpcService>();

        await app.StartAsync();

        try
        {
            string address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
            using GrpcChannel channel = GrpcChannel.ForAddress(address);

            Metadata S2sHeaders(string? userBearer = null)
            {
                var m = new Metadata
                {
                    { DefaultHeaderConstant.GrpcInterServiceAuthToken, tokenService.GenerateToken("SSO") },
                    { DefaultHeaderConstant.GrpcInterServiceServiceName, "SSO" }
                };
                if (!string.IsNullOrEmpty(userBearer))
                    m.Add("authorization", $"Bearer {userBearer}");
                return m;
            }

            Task<T> CallWith<T>(Metadata? headers, Func<IAcceptanceGrpcService, Task<T>> call)
            {
                CallInvoker invoker = channel.CreateCallInvoker();
                if (headers is not null)
                {
                    invoker = invoker.Intercept(m =>
                    {
                        foreach (Metadata.Entry entry in headers) m.Add(entry);
                        return m;
                    });
                }
                return call(invoker.CreateGrpcService<IAcceptanceGrpcService>());
            }

            // 1. [AllowAnonymous] works with no user token
            CommonResponse<string> pingRes = await CallWith(null, c => c.Ping());
            Assert.True(pingRes.Status);
            Assert.Equal("pong", pingRes.Data);

            // 2. [InterServiceOnly] succeeds EVEN with expired forwarded user Authorization header AND even when revocation store is unhydrated
            string expiredJwt = MintJwt(privKey, expiresUtc: DateTime.UtcNow.AddMinutes(-15));
            CommonResponse<string> s2sRes = await CallWith(S2sHeaders(expiredJwt), c => c.InternalOperation());
            Assert.True(s2sRes.Status);
            Assert.Equal("internal-ok", s2sRes.Data);

            // 3. Store outage (unhydrated store + FailClosedOnStoreOutage=true) -> StatusCode.Unavailable (503)
            string adminJwt = MintJwt(privKey, sub: "acc-admin", perm: (long)EPermission.Administrator, permVer: 5);
            RpcException outageEx = await Assert.ThrowsAsync<RpcException>(() =>
                CallWith(S2sHeaders(adminJwt), c => c.RestrictedAdminOp()));
            Assert.Equal(StatusCode.Unavailable, outageEx.StatusCode);

            // Hydrate store with CatalogVersion = 5 and overrides
            string restrictedCode = PermissionControllerCodeFormatter.Format(
                typeof(AcceptanceGrpcService),
                nameof(AcceptanceGrpcService.RestrictedAdminOp));

            await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 5, GeneratedUtc = DateTime.UtcNow });
            await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
            {
                CatalogVersion = 5,
                GeneratedUtc = DateTime.UtcNow,
                PermissionOverrides =
                [
                    new AccountPermissionSnapshotItem
                    {
                        AccountId = "acc-elevated",
                        PermissionVersion = 5,
                        Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [restrictedCode] = true }
                    },
                    new AccountPermissionSnapshotItem
                    {
                        AccountId = "acc-denied-override",
                        PermissionVersion = 5,
                        Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [restrictedCode] = false }
                    }
                ]
            });

            // 4. [PermissionController] allow via bitmask AND allow via explicit Enable override
            Assert.True((await CallWith(S2sHeaders(adminJwt), c => c.RestrictedAdminOp())).Status);
            string elevatedUserJwt = MintJwt(privKey, sub: "acc-elevated", perm: (long)EPermission.User, permVer: 5);
            Assert.True((await CallWith(S2sHeaders(elevatedUserJwt), c => c.RestrictedAdminOp())).Status);

            // 5. [PermissionController] 403 PermissionDenied via insufficient bitmask AND via explicit Disable override
            string plainUserJwt = MintJwt(privKey, sub: "acc-user", perm: (long)EPermission.User, permVer: 5);
            RpcException bitmaskDenied = await Assert.ThrowsAsync<RpcException>(() =>
                CallWith(S2sHeaders(plainUserJwt), c => c.RestrictedAdminOp()));
            Assert.Equal(StatusCode.PermissionDenied, bitmaskDenied.StatusCode);

            string overriddenAdminJwt = MintJwt(privKey, sub: "acc-denied-override", perm: (long)EPermission.Administrator, permVer: 5);
            RpcException overrideDenied = await Assert.ThrowsAsync<RpcException>(() =>
                CallWith(S2sHeaders(overriddenAdminJwt), c => c.RestrictedAdminOp()));
            Assert.Equal(StatusCode.PermissionDenied, overrideDenied.StatusCode);

            // 6. [PermissionController] 401 Unauthenticated + www-authenticate trailer on stale perm_ver
            string staleAdminJwt = MintJwt(privKey, sub: "acc-admin", perm: (long)EPermission.Administrator, permVer: 4);
            RpcException staleEx = await Assert.ThrowsAsync<RpcException>(() =>
                CallWith(S2sHeaders(staleAdminJwt), c => c.RestrictedAdminOp()));
            Assert.Equal(StatusCode.Unauthenticated, staleEx.StatusCode);
            Assert.Equal(
                TokenValidationMiddleware.StalePermissionVersionWwwAuthenticate,
                staleEx.Trailers.GetValue("www-authenticate"));

            // 7. Capacity exceeded -> StatusCode.Unavailable (503)
            int maxRevoked = app.Services.GetRequiredService<IOptions<EdgeSecurityOptions>>().Value.MaxRevokedEntries;
            for (int i = 0; i <= maxRevoked * 2 + 1; i++)
            {
                await revocationCache.MarkRevokedAsync($"grpc-cap-{i}", DateTimeOffset.UtcNow.AddMinutes(30));
            }
            Assert.True(revocationCache.IsCapacityExceeded);
            RpcException capEx = await Assert.ThrowsAsync<RpcException>(() =>
                CallWith(S2sHeaders(adminJwt), c => c.RestrictedAdminOp()));
            Assert.Equal(StatusCode.Unavailable, capEx.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // =========================================================================
    // Criterion 4: Sorted Content-Hash Catalog Sync Determinism
    // =========================================================================

    [Fact]
    public async Task C4_CatalogSync_Determinism_SkipUnchanged_AdditiveNoBump_DescriptionNoBump_BitmaskBump_NeverPrunes()
    {
        var store = new InMemoryPermStore();
        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var capturing = new CapturingSagaStrategy(store);
        var runtimeCtx = new SagaRuntimeContext(null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);
        var pg = new InMemoryPostgresFactoryWrapper();
        var permAdapter = new InMemoryPermAdapter(store);

        var svc = new AccountPermissionService(
            new InMemoryAuthAdapter(store),
            permAdapter,
            redisRepo,
            new InMemoryGroupAdapter(),
            pg,
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        long initialCatalogVersion = await redisRepo.GetPermissionCatalogVersion();

        static AccountPermissionControllerAddOrChangeCommand[] StampBatch(
            string hostCode,
            params AccountPermissionControllerAddOrChangeCommand[] raw)
        {
            PermissionCatalogEntry[] entries = raw.Select(c => new PermissionCatalogEntry
            {
                HostCode = hostCode,
                Code = c.Code,
                Permission = (long)c.Permission,
                RequiredPermission = c.RequiredPermission.HasValue ? (long)c.RequiredPermission.Value : 0L,
                Description = c.Description
            }).ToArray();
            Guid versionId = PermissionCatalogSyncService.ComputeDeterministicVersionId(entries);
            return raw.Select(c => c with { VersionId = versionId }).ToArray();
        }

        const string host = "NpOn.AcceptCatalog";
        var routeA = new AccountPermissionControllerAddOrChangeCommand
        {
            HostCode = host,
            ControllerName = $"{host}.Orders.Create",
            Permission = EPermission.User | EPermission.Administrator,
            RequiredPermission = EPermission.User,
            Description = "Create"
        };
        var routeB = new AccountPermissionControllerAddOrChangeCommand
        {
            HostCode = host,
            ControllerName = $"{host}.Orders.Delete",
            Permission = EPermission.Administrator,
            RequiredPermission = EPermission.Administrator,
            Description = "Delete"
        };

        // 1. Initial sync (forward order vs reverse order must produce identical version_id)
        AccountPermissionControllerAddOrChangeCommand[] batch1Forward = StampBatch(host, routeA, routeB);
        AccountPermissionControllerAddOrChangeCommand[] batch1Reverse = StampBatch(host, routeB, routeA);
        Assert.Equal(batch1Forward[0].VersionId, batch1Reverse[0].VersionId);
        Assert.Equal(5, batch1Forward[0].VersionId.Version);

        Assert.True((await svc.SyncPermissionWithController(batch1Forward)).Data);
        foreach (var c in batch1Forward)
        {
            store.Controllers[c.Code] = new AccountPermissionControllerRModel
            {
                HostCode = c.HostCode,
                VersionId = c.VersionId,
                Code = c.Code,
                Permission = c.Permission,
                RequiredPermission = c.RequiredPermission,
                Description = c.Description
            };
        }

        int mergedAfterInit = pg.MergedDomains.Count;
        Assert.Single(capturing.Plans);
        Assert.Equal(initialCatalogVersion, await redisRepo.GetPermissionCatalogVersion());
        Assert.Empty(capturing.OutboxEvents);

        // 2. Restart with unchanged attributes -> identical version_id, skips DB write, skips CatalogVersion bump
        AccountPermissionControllerAddOrChangeCommand[] restartBatch = StampBatch(host, routeB, routeA);
        Assert.Equal(batch1Forward[0].VersionId, restartBatch[0].VersionId);
        Assert.True((await svc.SyncPermissionWithController(restartBatch)).Data);
        Assert.Single(capturing.Plans);
        Assert.Equal(mergedAfterInit, pg.MergedDomains.Count);
        Assert.Equal(initialCatalogVersion, await redisRepo.GetPermissionCatalogVersion());
        Assert.Equal(0, permAdapter.DeleteOldVersionCalls);
        Assert.Equal(0, permAdapter.DeleteOrphanedCalls);

        // 3. Additive route -> updates catalog, does NOT bump CatalogVersion, does NOT reconcile
        var routeC = new AccountPermissionControllerAddOrChangeCommand
        {
            HostCode = host,
            ControllerName = $"{host}.Orders.List",
            Permission = EPermission.User,
            Description = "List"
        };
        AccountPermissionControllerAddOrChangeCommand[] additiveBatch = StampBatch(host, routeA, routeB, routeC);
        Assert.NotEqual(batch1Forward[0].VersionId, additiveBatch[0].VersionId);
        Assert.True((await svc.SyncPermissionWithController(additiveBatch)).Data);
        foreach (var c in additiveBatch)
        {
            store.Controllers[c.Code] = new AccountPermissionControllerRModel
            {
                HostCode = c.HostCode,
                VersionId = c.VersionId,
                Code = c.Code,
                Permission = c.Permission,
                RequiredPermission = c.RequiredPermission,
                Description = c.Description
            };
        }
        Assert.Equal(2, capturing.Plans.Count);
        Assert.Equal(initialCatalogVersion, await redisRepo.GetPermissionCatalogVersion());
        Assert.Empty(capturing.OutboxEvents);
        Assert.Empty(permAdapter.ReconciledCodes);

        // 4. Description-only edit on existing route -> does NOT bump CatalogVersion
        AccountPermissionControllerAddOrChangeCommand[] descBatch = StampBatch(host, routeA with { Description = "Create v2" }, routeB, routeC);
        Assert.True((await svc.SyncPermissionWithController(descBatch)).Data);
        foreach (var c in descBatch)
        {
            store.Controllers[c.Code] = store.Controllers[c.Code] with { VersionId = c.VersionId, Description = c.Description };
        }
        Assert.Equal(3, capturing.Plans.Count);
        Assert.Equal(initialCatalogVersion, await redisRepo.GetPermissionCatalogVersion());
        Assert.Empty(capturing.OutboxEvents);

        // 5. Bitmask change on existing route (RequiredPermission changed on routeA) -> DOES bump CatalogVersion & reconciles ONLY routeA
        AccountPermissionControllerAddOrChangeCommand[] bitmaskBatch = StampBatch(
            host,
            routeA with { Description = "Create v2", RequiredPermission = EPermission.Administrator },
            routeB,
            routeC);
        Assert.True((await svc.SyncPermissionWithController(bitmaskBatch)).Data);
        Assert.Equal(4, capturing.Plans.Count);
        long bumpedCatalogVersion = await redisRepo.GetPermissionCatalogVersion();
        Assert.True(bumpedCatalogVersion > initialCatalogVersion);

        SagaOutboxEvent catalogOutbox = Assert.Single(capturing.OutboxEvents);
        PermissionUpdatedEvent? catalogEv = JsonMode.FromJson<PermissionUpdatedEvent>(catalogOutbox.PayloadJson);
        Assert.NotNull(catalogEv);
        Assert.True(catalogEv!.IsCatalogBump);
        Assert.Equal(bumpedCatalogVersion, catalogEv.CatalogVersion);
        Assert.Equal([routeA.Code], permAdapter.ReconciledCodes.ToArray());
        Assert.Equal(0, permAdapter.DeleteOldVersionCalls);
        Assert.Equal(0, permAdapter.DeleteOrphanedCalls);
    }

    // =========================================================================
    // Test Helpers & Fakes
    // =========================================================================

    private static (ECDsaSecurityKey PrivateKey, JsonWebKey PublicJwk) CreateEs256Key(string kid)
    {
        ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var priv = new ECDsaSecurityKey(ecdsa) { KeyId = kid };
        var pubOnly = new ECDsaSecurityKey(ECDsa.Create(ecdsa.ExportParameters(includePrivateParameters: false))) { KeyId = kid };
        JsonWebKey jwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(pubOnly);
        jwk.Kid = kid;
        jwk.Use = "sig";
        jwk.Alg = SecurityAlgorithms.EcdsaSha256;
        return (priv, jwk);
    }

    private static string MintJwt(
        SecurityKey signingKey,
        string sub = "acc-1",
        string sid = "sid-1",
        string jti = "jti-1",
        long perm = 0,
        long permVer = 1,
        DateTime? expiresUtc = null)
    {
        DateTime now = DateTime.UtcNow;
        return JwtHandler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = TestIssuer,
            Audience = TestAudience,
            Claims = new Dictionary<string, object>
            {
                [SecurityClaimConstants.SubClaim] = sub,
                [SecurityClaimConstants.SessionIdClaim] = sid,
                [SecurityClaimConstants.JwtIdClaim] = jti,
                [SecurityClaimConstants.PermissionBitmaskClaim] = perm,
                [SecurityClaimConstants.PermissionVersionClaim] = permVer
            },
            IssuedAt = now,
            NotBefore = now.AddMinutes(-1),
            Expires = expiresUtc ?? now.AddMinutes(15),
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.EcdsaSha256)
        });
    }

    private sealed class AcceptanceOutboxStore : ISagaOutboxStore
    {
        private readonly ConcurrentQueue<SagaOutboxRecord> _pending = new();
        private readonly ConcurrentBag<long> _published = [];
        public IReadOnlyCollection<long> PublishedIds => _published;

        public void Enqueue(SagaOutboxRecord record) => _pending.Enqueue(record);

        public async Task WaitUntilAllPublishedAsync(int expectedCount, CancellationToken ct)
        {
            while (_published.Count < expectedCount && !ct.IsCancellationRequested)
                await Task.Delay(15, ct);
        }

        public Task<int> RecoverStaleClaimsAsync(int staleSeconds, CancellationToken ct = default) => Task.FromResult(0);
        public Task<IReadOnlyList<SagaOutboxRecord>> ClaimPendingBatchAsync(int batchSize, CancellationToken ct = default)
        {
            var batch = new List<SagaOutboxRecord>();
            while (batch.Count < batchSize && _pending.TryDequeue(out var rec)) batch.Add(rec);
            return Task.FromResult<IReadOnlyList<SagaOutboxRecord>>(batch);
        }
        public Task<IReadOnlyList<SagaOutboxRecord>> DrainPendingDlqAsync(int batchSize, Func<SagaOutboxRecord, CancellationToken, Task<bool>> dlqPublisher, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SagaOutboxRecord>>([]);
        public Task MarkPublishedAsync(long outboxId, CancellationToken ct = default)
        {
            _published.Add(outboxId);
            return Task.CompletedTask;
        }
        public Task MarkTransientFailureAsync(long outboxId, int nextRetryCount, string errorMessage, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkDeadLetterAsync(long outboxId, int nextRetryCount, string errorMessage, CancellationToken ct = default) => Task.CompletedTask;
        public Task MarkPendingDlqAsync(long outboxId, int nextRetryCount, string errorMessage, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseCausalFollowerAsync(long outboxId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoOpRelayTransport : ISagaOutboxTransport
    {
        public event Func<string?, long?, string, Task>? MessageReturnedAsync { add { } remove { } }
        public event Func<Task>? ReconnectedAsync { add { } remove { } }
        public Task<IAsyncDisposable?> BeginBatchSessionAsync(SagaOutboxRelayOptions options, CancellationToken ct = default) => Task.FromResult<IAsyncDisposable?>(null);
        public Task EnsureTopologyAsync(SagaOutboxRelayOptions options, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishAsync(SagaOutboxRecord record, SagaOutboxRelayOptions options, string? traceId, string? correlationId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TryPublishToDlqAsync(SagaOutboxRecord record, SagaOutboxRelayOptions options, string? traceId, string? correlationId, CancellationToken ct = default) => Task.FromResult(true);
    }

    public class RecordingChannelProxy : DispatchProxy
    {
        public int ExchangeDeclareCount { get; private set; }
        public List<(string Exchange, byte[] Body)> PublishedMessages { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            string name = targetMethod?.Name ?? string.Empty;
            if (name == "get_IsOpen")
                return true;
            if (name == nameof(IChannel.ExchangeDeclareAsync))
                ExchangeDeclareCount++;
            else if (name == nameof(IChannel.BasicPublishAsync) && args is { Length: >= 5 })
            {
                string exchange = args[0]?.ToString() ?? string.Empty;
                byte[] body = args[4] switch
                {
                    ReadOnlyMemory<byte> rom => rom.ToArray(),
                    byte[] arr => arr,
                    _ => []
                };
                PublishedMessages.Add((exchange, body));
            }

            if (targetMethod?.ReturnType == typeof(ValueTask))
                return ValueTask.CompletedTask;
            if (targetMethod?.ReturnType == typeof(Task))
                return Task.CompletedTask;
            return null;
        }
    }

    private sealed class FakeRabbitMqConnection : IRabbitMqConnection
    {
        public RecordingChannelProxy ChannelProxy { get; }
        public IChannel Channel { get; }
        public string RoutingKey => string.Empty;
        public string ExchangeName => AccountShareConstants.EdgeAuthInvalidationExchange;
        public event Func<Task>? ReconnectedAsync;

        public FakeRabbitMqConnection()
        {
            Channel = DispatchProxy.Create<IChannel, RecordingChannelProxy>();
            ChannelProxy = (RecordingChannelProxy)(object)Channel;
        }

        public async Task TriggerReconnectAsync()
        {
            if (ReconnectedAsync is not null)
                await ReconnectedAsync.Invoke();
        }

        public Task<string> AddDefaultQueue(string exchangeName, string queueName, bool isCreateNewExchangeWhenExisted = false, bool isCreateNewQueueWhenExisted = false, string? topicRoutingKey = null, ERabbitMqExchangeType exchangeType = ERabbitMqExchangeType.Direct)
            => Task.FromResult(queueName);
        public Task AddQueue(RabbitMqQueueProperty property, bool isCreateNewExchangeWhenExisted = false, bool isCreateNewQueueWhenExisted = false)
            => Task.CompletedTask;
    }

    private sealed class RecordingPostgresFactoryWrapper : IPostgresFactoryWrapper
    {
        public List<NpOnDbExecuteCommand> ExecutedCommands { get; } = [];
        public string? FactoryOptionCode => "acceptance-pg";
        public EDb GetDbType() => EDb.Postgres;

        private static NpOnWrapperResult Ok()
        {
            var r = new NpOnWrapperResult();
            r.SetSuccess();
            return r;
        }

        public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand)
        {
            ExecutedCommands.Add(npOnExecuteCommand);
            return Task.FromResult<INpOnWrapperResult?>(Ok());
        }
        public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Task.FromResult(new List<T>());
        public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Task.FromResult(new List<T>());
        public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) => Task.FromResult<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?>(new());
        public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain => new NpOnDbCommand(EDb.Postgres, "-- rec");
        public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
    }

    private sealed class ThrowingRedisFactoryWrapper : IRedisFactoryWrapper
    {
        public string? FactoryOptionCode => "down-redis";
        public EDb GetDbType() => EDb.Redis;
        private static Task<T> Fail<T>() => Task.FromException<T>(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Simulated Redis outage"));
        public Task<INpOnWrapperResult?> GetAsBaseResult(string key) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> SetAsBaseResult(string key, string value, TimeSpan? expiry = null) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> DeleteAsBaseResult(string key) => Fail<INpOnWrapperResult?>();
        public Task<RedisValueWrapper?> Get(string key) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> Set(string key, string value, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> Delete(string key) => Fail<RedisValueWrapper?>();
        public Task<INpOnWrapperResult?> GetManyAsBaseResult(params string[] keys) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> SetManyAsBaseResult(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> DeleteManyAsBaseResult(params string[] keys) => Fail<INpOnWrapperResult?>();
        public Task<RedisValueWrapper?> GetMany(params string[] keys) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SetMany(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> DeleteMany(params string[] keys) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> CustomizeString(string commandText) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> CustomizeCommand(INpOnDbCommand command) => Fail<RedisValueWrapper?>();
        public Task<INpOnWrapperResult?> CustomizeStringAsBaseResult(string commandText) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> CustomizeCommandAsBaseResult(INpOnDbCommand command) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> Publish(string channel) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> Subscribe(BaseBroadcastMessage message) => Fail<INpOnWrapperResult?>();
        public Task<RedisValueWrapper?> SetIfNotExistsAsync(string key, string value, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> StringIncrementAsync(string key, long value = 1, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> HashGetAsync(string key, string field) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> HashSetEntryAsync(string key, string field, string value, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> HashSetAsync(string key, HashEntry[] entries, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisHashWrapper?> HashGetAllAsync(string key) => Fail<RedisHashWrapper?>();
        public Task<RedisValueWrapper?> HashDeleteAsync(string key, string field) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> HashDeleteAsync(string key, params string[] fields) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SetAddAsync(string key, string member, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SetAddAsync(string key, string[] members, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SetRemoveAsync(string key, string member) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SetRemoveAsync(string key, string[] members) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SetMembersAsync(string key) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SortedSetAddAsync(string key, string member, double score, TimeSpan? expiry = null) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string member) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string[] members) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SortedSetRangeByScoreAsync(string key, double minScore = double.NegativeInfinity, double maxScore = double.PositiveInfinity, Exclude exclude = Exclude.None, Order order = Order.Ascending, long skip = 0, long take = -1) => Fail<RedisValueWrapper?>();
        public Task<RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(string key, double minScore = double.NegativeInfinity, double maxScore = double.PositiveInfinity, Exclude exclude = Exclude.None) => Fail<RedisValueWrapper?>();
        public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Fail<INpOnWrapperResult?>();
        public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Fail<List<T>>();
        public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Fail<List<T>>();
        public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Fail<INpOnWrapperResult?>();
        public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) => Fail<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?>();
        public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain => new NpOnDbCommand(EDb.Redis, "-- down");
        public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Fail<INpOnWrapperResult?>();
        public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Fail<INpOnWrapperResult?>();
    }

    private sealed class CapturingSagaStrategy(InMemoryPermStore? store = null) : ISagaPostgresMergeStrategy
    {
        public List<SagaTransactionExecutionPlan> Plans { get; } = [];
        public List<SagaOutboxEvent> OutboxEvents { get; } = [];

        public bool CanHandle(IBulkCapableFactoryWrapper repository) => true;

        public Task<SagaCommitResult> CommitAsync(SagaTransactionExecutionPlan plan, CancellationToken cancellationToken = default)
        {
            Plans.Add(plan);
            OutboxEvents.AddRange(plan.ExplicitOutboxEvents);
            foreach (SagaDomainBatchOp op in plan.DomainOps)
            {
                if (plan.Repository is InMemoryPostgresFactoryWrapper pg)
                {
                    if (op.Action == ERepositoryAction.Add) pg.AddedDomains.AddRange(op.Domains);
                    else if (op.Action == ERepositoryAction.Update) pg.UpdatedDomains.AddRange(op.Domains);
                    else if (op.Action == ERepositoryAction.Merge) pg.MergedDomains.AddRange(op.Domains);
                }

                if (store is null) continue;
                foreach (AccountPermissionException exc in op.Domains.OfType<AccountPermissionException>())
                {
                    string accKey = exc.AccountId.ToString("D");
                    List<AccountPermissionExceptionRModel> list = store.Exceptions.GetOrAdd(accKey, static _ => []);
                    list.RemoveAll(x => string.Equals(x.ControllerCode, exc.ControllerCode, StringComparison.OrdinalIgnoreCase));
                    if (op.Action != ERepositoryAction.Delete)
                    {
                        list.Add(new AccountPermissionExceptionRModel
                        {
                            AccountId = exc.AccountId,
                            ControllerCode = exc.ControllerCode,
                            AccessPermission = exc.AccessPermission
                        });
                    }
                }
            }
            return Task.FromResult(new SagaCommitResult { Succeeded = true, OutboxInsertedCount = plan.ExplicitOutboxEvents.Count });
        }
    }

    private sealed class InMemoryPermStore
    {
        public ConcurrentDictionary<string, AccountRModel> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, List<AccountPermissionExceptionRModel>> Exceptions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, AccountPermissionControllerRModel> Controllers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class InMemoryAuthAdapter(InMemoryPermStore store) : IAuthenticationStorageAdapter
    {
        public Task<List<AccountRModel>?> AccountGetByNumberPhoneOrEmailOrUsername(string p, string e, string u)
            => Task.FromResult<List<AccountRModel>?>(store.Accounts.Values.Where(a =>
                (!string.IsNullOrWhiteSpace(u) && string.Equals(a.UserName, u, StringComparison.Ordinal)) ||
                (!string.IsNullOrWhiteSpace(e) && string.Equals(a.Email, e, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(p) && string.Equals(a.PhoneNumber, p, StringComparison.Ordinal))).ToList());
        public Task<AccountRModel?> AccountGetByUsernameAndPassword(string u, string p) => Task.FromResult<AccountRModel?>(null);
        public Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string rt) => Task.FromResult<List<AccountLoginRModel>?>([]);
        public Task<AccountRModel?> AccountGetById(string accountId) => Task.FromResult(store.Accounts.GetValueOrDefault(accountId));
        public Task<List<AccountRModel>?> AccountGetByIds(string[]? ids)
            => Task.FromResult<List<AccountRModel>?>((ids ?? []).Select(id => store.Accounts.GetValueOrDefault(id)).Where(x => x != null).Cast<AccountRModel>().ToList());
        public Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sid) => Task.FromResult<AccountLoginRModel?>(null);
        public Task<List<AccountRModel>?> AccountGetDisabledIds()
            => Task.FromResult<List<AccountRModel>?>(store.Accounts.Values.Where(a => a.Status != EAccountStatus.Active).ToList());
        public string GetEmbeddedSchemaSql() => string.Empty;
    }

    private sealed class InMemoryPermAdapter(InMemoryPermStore store) : IAccountPermissionStorageAdapter
    {
        public int DeleteOldVersionCalls { get; private set; }
        public int DeleteOrphanedCalls { get; private set; }
        public List<string> ReconciledCodes { get; } = [];

        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId)
            => Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.GetValueOrDefault(accountId) ?? []);
        public Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId)
        {
            DeleteOldVersionCalls++;
            return Task.FromResult(true);
        }
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountIdAndControllerCodes(string accountId, string[] controllerCodes)
            => Task.FromResult<List<AccountPermissionExceptionRModel>?>([]);
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByCodes(string[]? codes)
            => Task.FromResult<List<AccountPermissionControllerRModel>?>((codes ?? []).Select(c => store.Controllers.GetValueOrDefault(c)).Where(c => c != null).Cast<AccountPermissionControllerRModel>().ToList());
        public Task<bool> AccountPermissionExceptionDeleteOrphaned()
        {
            DeleteOrphanedCalls++;
            return Task.FromResult(true);
        }
        public Task<bool> AccountPermissionExceptionsReconcileByControllerCodes(string[] controllerCodes)
        {
            ReconciledCodes.AddRange(controllerCodes);
            return Task.FromResult(true);
        }
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetAllActive()
            => Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.Values.SelectMany(x => x).ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetAll()
            => Task.FromResult<List<AccountPermissionControllerRModel>?>(store.Controllers.Values.ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByHostCode(string hostCode)
            => Task.FromResult<List<AccountPermissionControllerRModel>?>(store.Controllers.Values.Where(c => string.Equals(c.HostCode, hostCode, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private sealed class InMemoryGroupAdapter : IAccountGroupStorageAdapter
    {
        public Task<List<AccountGroupRModel>?> AccountGroupGetByGroupIds(string[] groupIds, int pageSize, int pageIndex)
            => Task.FromResult<List<AccountGroupRModel>?>([]);
    }
}
