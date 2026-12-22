using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Controllers.NpOn.SSO.Controllers;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.LocalQueryCatalog;
using NpOn.Security.Grpc;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using Common.Extensions.NpOn.Saga.Ports;
using Common.Extensions.NpOn.Saga.Runtime;
using NpOn.Hosting.AspNetCore.Health;

namespace NpOn.Integration.Tests;

public sealed class V3RemediationUnifiedArchTests
{
    private const string TestIssuer = "https://sso.remediation.local";
    private const string TestAudience = "npon-remediation-api";

    [Fact]
    public async Task DualLayer_LogicalCapabilityCode_EnableAndDisableOverrides_EnforcedConsistentlyAcrossSsoAndAccountService()
    {
        // 1. Seed multi-host catalog rows (both NpOn.SSO and NpOn.AccountService share the SAME logical capability code!)
        var store = new MultiHostPermStore();
        Guid regularUserId = IndexerMode.CreateGuidV7();
        Guid adminUserId = IndexerMode.CreateGuidV7();
        Guid targetAccountId = IndexerMode.CreateGuidV7();
        string regularUserStr = regularUserId.ToString("D");
        string adminUserStr = adminUserId.ToString("D");

        store.Accounts[regularUserStr] = new AccountRModel
        {
            Id = regularUserId,
            UserName = "dual_layer_user",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };
        store.Accounts[adminUserStr] = new AccountRModel
        {
            Id = adminUserId,
            UserName = "dual_layer_admin",
            Status = EAccountStatus.Active,
            Permission = EPermission.Administrator
        };
        store.Accounts[targetAccountId.ToString("D")] = new AccountRModel
        {
            Id = targetAccountId,
            UserName = "dual_layer_target",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };

        store.ControllerRows.Add(new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.SSO",
            Code = AccountPermissionCodes.AccountStatusChange,
            Permission = EPermission.SystemAdministrator | EPermission.Administrator
        });
        store.ControllerRows.Add(new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.AccountService",
            Code = AccountPermissionCodes.AccountStatusChange,
            Permission = EPermission.SystemAdministrator | EPermission.Administrator
        });

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var capturingSaga = new CapturingSagaStrategy();
        var runtimeCtx = new SagaRuntimeContext(null, null, null, null, new NpOnSagaCoreOptions(), null, capturingSaga);
        var pg = new InMemoryPostgresFactoryWrapper();
        var permService = new AccountPermissionService(
            new MultiHostAuthAdapter(store),
            new MultiHostPermAdapter(store),
            redisRepo,
            new EmptyGroupAdapter(),
            pg,
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        // 2. Grant Enable override to non-admin AND Disable override to admin on logical code (multi-host rows MUST not throw!)
        CommonResponse<bool> enableRes = await permService.AddOrChangeAccountPermissionException(
        [
            new AccountPermissionExceptionAddOrChangeCommand
            {
                AccountId = regularUserId,
                ControllerCode = AccountPermissionCodes.AccountStatusChange,
                AccessPermission = EPermissionAccessController.Enable
            }
        ]);
        Assert.True(enableRes.Status && enableRes.Data, enableRes.Message);

        CommonResponse<bool> disableRes = await permService.AddOrChangeAccountPermissionException(
        [
            new AccountPermissionExceptionAddOrChangeCommand
            {
                AccountId = adminUserId,
                ControllerCode = AccountPermissionCodes.AccountStatusChange,
                AccessPermission = EPermissionAccessController.Disable
            }
        ]);
        Assert.True(disableRes.Status && disableRes.Data, disableRes.Message);

        List<PermissionUpdatedEvent> outboxEvents = capturingSaga.OutboxEvents
            .Where(e => e.EventType == nameof(PermissionUpdatedEvent))
            .Select(e => JsonMode.FromJson<PermissionUpdatedEvent>(e.PayloadJson)!)
            .ToList();
        Assert.Equal(2, outboxEvents.Count);

        PermissionUpdatedEvent userOverrideEvent = Assert.Single(outboxEvents, e => e.AccountId == regularUserId);
        PermissionUpdatedEvent adminOverrideEvent = Assert.Single(outboxEvents, e => e.AccountId == adminUserId);
        Assert.True(userOverrideEvent.PermissionOverrides![AccountPermissionCodes.AccountStatusChange]);
        Assert.False(adminOverrideEvent.PermissionOverrides![AccountPermissionCodes.AccountStatusChange]);

        // 3. Mint real ES256 JWTs for both users using AccountService's AsymmetricJwtTokenIssuer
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

        IssuedJwtToken elevatedUserJwt = issuer.IssueToken(
            store.Accounts[regularUserStr],
            EAuthentication.WebApp,
            ELoginType.Default,
            permissionVersion: userOverrideEvent.PermissionVersion);
        IssuedJwtToken blockedAdminJwt = issuer.IssueToken(
            store.Accounts[adminUserStr],
            EAuthentication.WebApp,
            ELoginType.Default,
            permissionVersion: adminOverrideEvent.PermissionVersion);

        // 4. Layer 1 — NpOn.SSO Edge HTTP PermissionValidationMiddleware against real AccountController.ChangeAccountStatus!
        var edgeOpts = Options.Create(new EdgeSecurityOptions
        {
            Issuer = TestIssuer,
            Audience = TestAudience,
            FailClosedOnStoreOutage = true,
            MaxStaleWindowSeconds = 300
        });
        using var ssoJwks = new JwksKeyProvider(null, new EmptyHttpClientFactory(), NullLogger<JwksKeyProvider>.Instance);
        ssoJwks.UpdateKeys(issuer.GetPublicSigningKeys());
        var ssoRevocation = new InMemoryTokenRevocationCache(edgeOpts);
        var ssoEvaluator = new FailClosedEdgePermissionEvaluator();
        var ssoSubscriber = new EdgeAuthInvalidationSubscriber(ssoRevocation, ssoEvaluator);

        await ssoRevocation.ApplySnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });
        await ssoEvaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });
        foreach (PermissionUpdatedEvent ev in outboxEvents)
        {
            await ssoSubscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
            {
                EventId = ev.EventId,
                EventType = EdgeAuthInvalidationType.PermissionUpdated,
                AccountId = ev.AccountId!.Value.ToString("D"),
                PermissionVersion = ev.PermissionVersion,
                CatalogVersion = ev.CatalogVersion,
                PermissionOverrides = ev.PermissionOverrides,
                IsFullAccountOverrideMap = ev.IsFullAccountOverrideMap,
                OccurredUtc = DateTime.UtcNow
            });
        }

        MethodInfo ssoAction = typeof(AccountController).GetMethod(nameof(AccountController.ChangeAccountStatus))!;
        PermissionControllerAttribute ssoPermAttr = ssoAction.GetCustomAttribute<PermissionControllerAttribute>()!;
        PermissionRequiredAttribute ssoReqAttr = ssoAction.GetCustomAttribute<PermissionRequiredAttribute>()!;
        Assert.Equal(AccountPermissionCodes.AccountStatusChange, ssoPermAttr.Code);

        async Task<(bool NextCalled, int StatusCode)> InvokeSsoEdgeAsync(string accessToken, AccountRModel acc, long permVer)
        {
            bool nextCalled = false;
            var middleware = new PermissionValidationMiddleware(
                _ => { nextCalled = true; return Task.CompletedTask; },
                ssoEvaluator);

            var httpCtx = new DefaultHttpContext();
            httpCtx.Request.Path = "/api/Account/ChangeAccountStatus";
            httpCtx.Request.Headers.Authorization = $"Bearer {accessToken}";
            httpCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(SecurityClaimConstants.SubClaim, acc.Id.ToString("D")),
                new Claim(SecurityClaimConstants.PermissionBitmaskClaim, ((long)acc.Permission!.Value).ToString(CultureInfo.InvariantCulture)),
                new Claim(SecurityClaimConstants.PermissionVersionClaim, permVer.ToString(CultureInfo.InvariantCulture))
            ], "Bearer"));
            httpCtx.SetEndpoint(new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(
                    new ControllerActionDescriptor
                    {
                        ControllerName = "Account",
                        ActionName = nameof(AccountController.ChangeAccountStatus),
                        ControllerTypeInfo = typeof(AccountController).GetTypeInfo(),
                        MethodInfo = ssoAction
                    },
                    ssoPermAttr,
                    ssoReqAttr),
                "SSO.ChangeAccountStatus"));

            var contextSvc = new ContextService(
                NullLogger<ContextService>.Instance,
                new HttpContextAccessor { HttpContext = httpCtx },
                ssoJwks,
                edgeOpts);

            await middleware.InvokeAsync(httpCtx, contextSvc);
            return (nextCalled, httpCtx.Response.StatusCode);
        }

        // SSO Layer: non-admin with Enable override PASSES; admin with Disable override is BLOCKED (403)!
        (bool ssoUserPassed, int ssoUserStatus) = await InvokeSsoEdgeAsync(
            elevatedUserJwt.AccessToken, store.Accounts[regularUserStr], userOverrideEvent.PermissionVersion);
        Assert.True(ssoUserPassed);
        Assert.Equal(StatusCodes.Status200OK, ssoUserStatus);

        (bool ssoAdminPassed, int ssoAdminStatus) = await InvokeSsoEdgeAsync(
            blockedAdminJwt.AccessToken, store.Accounts[adminUserStr], adminOverrideEvent.PermissionVersion);
        Assert.False(ssoAdminPassed);
        Assert.Equal(StatusCodes.Status403Forbidden, ssoAdminStatus);

        // 5. Layer 2 — AccountService gRPC GrpcPermissionAuthorizationInterceptor against real AuthenticationService.ChangeAccountStatus!
        var s2sTokenService = new InterServiceTokenService("DualLayer-S2S-Secret-Key-At-Least-32-Chars!");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2));
        builder.Services.AddNpOnGrpc(o => o.EnableUnencrypted = true);
        builder.Services.AddSingleton<IInterServiceTokenService>(s2sTokenService);
        builder.Services.AddSingleton<NpOn.Data.Postgres.IPostgresFactoryWrapper>(pg);
        builder.Services.AddSingleton<IAuthenticationStorageAdapter>(new MultiHostAuthAdapter(store));
        builder.Services.AddSingleton<IAccountPermissionInternalService>(permService);
        builder.Services.AddSingleton<IAccountTokenAndPermissionRedisRepository>(redisRepo);
        builder.Services.AddSingleton(issuer);
        builder.Services.AddSingleton(Options.Create(jwtOpts));
        builder.Services.AddSingleton<ISagaRuntimeAccessor>(new SagaRuntimeAccessor(runtimeCtx));
        builder.Services.AddTransient<AuthenticationService>();
        builder.Services.AddNpOnGrpcAuthorization(configure: o =>
        {
            o.Issuer = TestIssuer;
            o.Audience = TestAudience;
            o.FailClosedOnStoreOutage = true;
            o.MaxStaleWindowSeconds = 300;
        });

        await using WebApplication app = builder.Build();
        app.Services.GetRequiredService<IJwksKeyProvider>().UpdateKeys(issuer.GetPublicSigningKeys());
        ITokenRevocationCache acctRevocation = app.Services.GetRequiredService<ITokenRevocationCache>();
        IEdgePermissionEvaluator acctEvaluator = app.Services.GetRequiredService<IEdgePermissionEvaluator>();
        var acctSubscriber = new EdgeAuthInvalidationSubscriber(acctRevocation, acctEvaluator);

        await acctRevocation.ApplySnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });
        await acctEvaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });
        foreach (PermissionUpdatedEvent ev in outboxEvents)
        {
            await acctSubscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
            {
                EventId = ev.EventId,
                EventType = EdgeAuthInvalidationType.PermissionUpdated,
                AccountId = ev.AccountId!.Value.ToString("D"),
                PermissionVersion = ev.PermissionVersion,
                CatalogVersion = ev.CatalogVersion,
                PermissionOverrides = ev.PermissionOverrides,
                IsFullAccountOverrideMap = ev.IsFullAccountOverrideMap,
                OccurredUtc = DateTime.UtcNow
            });
        }

        app.UseRouting();
        app.UseGrpcServerAuth(requireAuth: true, authMode: EInterServiceAuthMode.Jwt, protectAllNonAnonymousEndpoints: true);
        app.MapGrpcService<AuthenticationService>();

        await app.StartAsync();
        try
        {
            string address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
            using GrpcChannel channel = GrpcChannel.ForAddress(address);

            IAuthenticationService CreateClient(string userJwt)
            {
                CallInvoker invoker = channel.CreateCallInvoker().Intercept(m =>
                {
                    m.Add(DefaultHeaderConstant.GrpcInterServiceAuthToken, s2sTokenService.GenerateToken("SSO"));
                    m.Add(DefaultHeaderConstant.GrpcInterServiceServiceName, "SSO");
                    m.Add("authorization", $"Bearer {userJwt}");
                    return m;
                });
                return invoker.CreateGrpcService<IAuthenticationService>();
            }

            // AccountService gRPC Layer: non-admin with Enable override PASSES real AuthenticationService.ChangeAccountStatus!
            CommonResponse<bool> grpcUserRes = await CreateClient(elevatedUserJwt.AccessToken)
                .ChangeAccountStatus(new AccountSetStatusCommand
                {
                    AccountId = targetAccountId,
                    AccountStatus = EAccountStatus.Locked
                });
            Assert.True(grpcUserRes.Status && grpcUserRes.Data, grpcUserRes.Message);

            // AccountService gRPC Layer: admin with Disable override is BLOCKED with PermissionDenied!
            RpcException grpcAdminDenied = await Assert.ThrowsAsync<RpcException>(() =>
                CreateClient(blockedAdminJwt.AccessToken).ChangeAccountStatus(new AccountSetStatusCommand
                {
                    AccountId = targetAccountId,
                    AccountStatus = EAccountStatus.Active
                }));
            Assert.Equal(StatusCode.PermissionDenied, grpcAdminDenied.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task AccountPermissionService_FailedSagaCommit_DoesNotMutateRedisVersions()
    {
        var store = new MultiHostPermStore();
        Guid accountId = IndexerMode.CreateGuidV7();
        string accountIdStr = accountId.ToString("D");

        store.Accounts[accountIdStr] = new AccountRModel
        {
            Id = accountId,
            UserName = "precommit_guard_user",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };
        store.ControllerRows.Add(new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.SSO",
            VersionId = Guid.CreateVersion7(),
            Code = AccountPermissionCodes.AccountStatusChange,
            Permission = EPermission.Administrator
        });

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        long initialCatalogVersion = await redisRepo.GetPermissionCatalogVersion();
        long initialAccountVersion = await redisRepo.GetAccountPermissionVersionAsync(accountIdStr);

        var failingSaga = new FailingSagaStrategy();
        var runtimeCtx = new SagaRuntimeContext(null, null, null, null, new NpOnSagaCoreOptions(), null, failingSaga);
        var svc = new AccountPermissionService(
            new MultiHostAuthAdapter(store),
            new MultiHostPermAdapter(store),
            redisRepo,
            new EmptyGroupAdapter(),
            new InMemoryPostgresFactoryWrapper(),
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        // 1. AddOrChangeAccountPermissionException fails on PG commit -> Redis account version MUST NOT change!
        CommonResponse<bool> excRes = await svc.AddOrChangeAccountPermissionException(
        [
            new AccountPermissionExceptionAddOrChangeCommand
            {
                AccountId = accountId,
                ControllerCode = AccountPermissionCodes.AccountStatusChange,
                AccessPermission = EPermissionAccessController.Enable
            }
        ]);
        Assert.False(excRes.Status);
        Assert.Equal(initialAccountVersion, await redisRepo.GetAccountPermissionVersionAsync(accountIdStr));
        Assert.Equal(initialCatalogVersion, await redisRepo.GetPermissionCatalogVersion());

        // 2. ChangeAccountBasePermissionAsync fails on PG commit -> Redis account version MUST NOT change!
        CommonResponse<bool> baseRes = await svc.ChangeAccountBasePermissionAsync(accountId, EPermission.Administrator);
        Assert.False(baseRes.Status);
        Assert.Equal(initialAccountVersion, await redisRepo.GetAccountPermissionVersionAsync(accountIdStr));

        // 3. SyncPermissionWithController bitmask change fails on PG commit -> Redis catalog version MUST NOT change!
        CommonResponse<bool> syncRes = await svc.SyncPermissionWithController(
        [
            new AccountPermissionControllerAddOrChangeCommand
            {
                HostCode = "NpOn.SSO",
                VersionId = Guid.CreateVersion7(),
                ControllerName = AccountPermissionCodes.AccountStatusChange,
                Permission = EPermission.User | EPermission.Administrator
            }
        ]);
        Assert.False(syncRes.Status);
        Assert.Equal(initialCatalogVersion, await redisRepo.GetPermissionCatalogVersion());
    }

    [Fact]
    public async Task AccountServiceReadinessCheck_RequiresHydratedRevocationCacheAndCachedJwksKeys()
    {
        var catalog = new FakeLocalQueryCatalogClient { QueryCount = 21 };
        var bootstrapState = new AccountSchemaBootstrapState();
        var edgeOpts = new StaticOptionsMonitor<EdgeSecurityOptions>(new EdgeSecurityOptions
        {
            Issuer = TestIssuer,
            Audience = TestAudience,
            FailClosedOnStoreOutage = true,
            MaxStaleWindowSeconds = 300
        });
        var revocationCache = new InMemoryTokenRevocationCache(Options.Create(edgeOpts.CurrentValue));
        using var jwksProvider = new JwksKeyProvider(null, new EmptyHttpClientFactory(), NullLogger<JwksKeyProvider>.Instance);

        var check = new AccountServiceReadinessCheck(
            catalog,
            bootstrapState,
            revocationCache,
            jwksProvider,
            edgeOpts);

        // 1. Unhydrated revocation cache -> Unready!
        ReadinessCheckResult r1 = await check.CheckAsync();
        Assert.False(r1.IsReady);
        Assert.Contains("hydrated", r1.Reason, StringComparison.OrdinalIgnoreCase);

        // 2. Hydrate revocation cache, but no JWKS keys yet -> STILL Unready!
        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 1,
            GeneratedUtc = DateTime.UtcNow
        });
        ReadinessCheckResult r2 = await check.CheckAsync();
        Assert.False(r2.IsReady);
        Assert.Contains("JWKS", r2.Reason, StringComparison.OrdinalIgnoreCase);

        // 3. Load JWKS signing keys -> Ready!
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
        jwksProvider.UpdateKeys(issuer.GetPublicSigningKeys());

        ReadinessCheckResult r3 = await check.CheckAsync();
        Assert.True(r3.IsReady);

        // 4. Empty catalog -> Unready!
        catalog.QueryCount = 0;
        ReadinessCheckResult r4 = await check.CheckAsync();
        Assert.False(r4.IsReady);
    }

    [Fact]
    public void AccountService_EdgeSecurityOptions_InheritsCustomJwtIssuer_WhenNotExplicitlyOverridden()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtIssuer:Issuer"] = "https://custom-issuer.example.com",
                ["JwtIssuer:Audience"] = "custom-aud"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddOptions<JwtIssuerOptions>().Bind(config.GetSection(JwtIssuerOptions.SectionName));
        services.AddNpOnEdgeSecurity(config);
        services.AddOptions<EdgeSecurityOptions>()
            .Configure<IOptions<JwtIssuerOptions>>((edgeOpts, jwtOpts) =>
            {
                if (string.IsNullOrWhiteSpace(config["EdgeSecurity:Issuer"]))
                    edgeOpts.Issuer = jwtOpts.Value.Issuer;
                if (string.IsNullOrWhiteSpace(config["EdgeSecurity:Audience"]))
                    edgeOpts.Audience = jwtOpts.Value.Audience;
            });

        using ServiceProvider sp = services.BuildServiceProvider();
        EdgeSecurityOptions resolved = sp.GetRequiredService<IOptions<EdgeSecurityOptions>>().Value;
        Assert.Equal("https://custom-issuer.example.com", resolved.Issuer);
        Assert.Equal("custom-aud", resolved.Audience);
    }

    // =========================================================================
    // Test Doubles
    // =========================================================================

    private sealed class MultiHostPermStore
    {
        public ConcurrentDictionary<string, AccountRModel> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, List<AccountPermissionExceptionRModel>> Exceptions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<AccountPermissionControllerRModel> ControllerRows { get; } = [];
    }

    private sealed class MultiHostAuthAdapter(MultiHostPermStore store) : IAuthenticationStorageAdapter
    {
        public Task<List<AccountRModel>?> AccountGetByNumberPhoneOrEmailOrUsername(string p, string e, string u) => Task.FromResult<List<AccountRModel>?>([]);
        public Task<AccountRModel?> AccountGetByUsernameAndPassword(string u, string p) => Task.FromResult<AccountRModel?>(null);
        public Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string rt) => Task.FromResult<List<AccountLoginRModel>?>([]);
        public Task<AccountRModel?> AccountGetById(string accountId) => Task.FromResult(store.Accounts.GetValueOrDefault(accountId));
        public Task<List<AccountRModel>?> AccountGetByIds(string[]? ids) =>
            Task.FromResult<List<AccountRModel>?>((ids ?? []).Select(id => store.Accounts.GetValueOrDefault(id)).Where(x => x != null).Cast<AccountRModel>().ToList());
        public Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sid) => Task.FromResult<AccountLoginRModel?>(null);
        public Task<List<AccountRModel>?> AccountGetDisabledIds() =>
            Task.FromResult<List<AccountRModel>?>(store.Accounts.Values.Where(a => a.Status != EAccountStatus.Active).ToList());
        public string GetEmbeddedSchemaSql() => string.Empty;
    }

    private sealed class MultiHostPermAdapter(MultiHostPermStore store) : IAccountPermissionStorageAdapter
    {
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.GetValueOrDefault(accountId) ?? []);
        public Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId) => Task.FromResult(true);
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountIdAndControllerCodes(string accountId, string[] controllerCodes) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>([]);
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByCodes(string[]? codes)
        {
            HashSet<string> codeSet = new(codes ?? [], StringComparer.OrdinalIgnoreCase);
            return Task.FromResult<List<AccountPermissionControllerRModel>?>(
                store.ControllerRows.Where(c => codeSet.Contains(c.Code)).ToList());
        }
        public Task<bool> AccountPermissionExceptionDeleteOrphaned() => Task.FromResult(true);
        public Task<bool> AccountPermissionExceptionsReconcileByControllerCodes(string[] controllerCodes) => Task.FromResult(true);
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetAllActive() =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.Values.SelectMany(x => x).ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetAll() =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(store.ControllerRows.ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByHostCode(string hostCode) =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(
                store.ControllerRows.Where(c => string.Equals(c.HostCode, hostCode, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private sealed class EmptyGroupAdapter : IAccountGroupStorageAdapter
    {
        public Task<List<AccountGroupRModel>?> AccountGroupGetByGroupIds(string[] groupIds, int pageSize, int pageIndex) =>
            Task.FromResult<List<AccountGroupRModel>?>([]);
    }

    private sealed class CapturingSagaStrategy : ISagaPostgresMergeStrategy
    {
        public List<SagaOutboxEvent> OutboxEvents { get; } = [];
        public bool CanHandle(IBulkCapableFactoryWrapper repository) => true;
        public Task<SagaCommitResult> CommitAsync(SagaTransactionExecutionPlan plan, CancellationToken cancellationToken = default)
        {
            OutboxEvents.AddRange(plan.ExplicitOutboxEvents);
            return Task.FromResult(new SagaCommitResult { Succeeded = true, OutboxInsertedCount = plan.ExplicitOutboxEvents.Count });
        }
    }

    private sealed class FailingSagaStrategy : ISagaPostgresMergeStrategy
    {
        public bool CanHandle(IBulkCapableFactoryWrapper repository) => true;
        public Task<SagaCommitResult> CommitAsync(SagaTransactionExecutionPlan plan, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SagaCommitResult { Succeeded = false });
    }

    private sealed class FakeLocalQueryCatalogClient : ILocalQueryCatalogClient
    {
        public int QueryCount { get; set; }
        public int Count => QueryCount;
        public ValueTask<Common.Extensions.NpOn.CommonDb.DbCommands.NpOnDbExecuteCommand?> GetExecCommandAsync(
            string code, EDb dbType, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<Common.Extensions.NpOn.CommonDb.DbCommands.NpOnDbExecuteCommand?>(null);
        public ValueTask<LocalQueryCatalogEntry?> GetEntryAsync(
            string code, EDb dbType, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<LocalQueryCatalogEntry?>(null);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class EmptyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class TestHostEnvironment(string envName) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "NpOn.Integration.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
