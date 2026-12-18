using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Controllers.NpOn.SSO.Controllers;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using MicroServices.Tracker.Service.NpOn.TrackerService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.Security.EdgeSync;
using NpOn.Security.EdgeSync.Services;
using NpOn.Security.Grpc;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using AccountHostingApp = MicroServices.Account.Service.NpOn.AccountService.Services.HostingApp;

namespace NpOn.Integration.Tests;

public sealed class M4SecurityAndCatalogSyncTests
{
    [Fact]
    public async Task R1_AccountHostingApp_RunsAccountAndSagaDdlUnderAdvisoryLock_AndThrowsOnFailure()
    {
        string tempDir = AppContext.BaseDirectory;
        string migrationsDir = Path.Combine(tempDir, "Migrations");
        Directory.CreateDirectory(migrationsDir);
        string sagaFile = Path.Combine(migrationsDir, "V001__saga_core.sql");
        bool createdDummySaga = false;
        if (!File.Exists(sagaFile))
        {
            await File.WriteAllTextAsync(sagaFile, "CREATE TABLE IF NOT EXISTS public.saga_outbox (outbox_id BIGSERIAL PRIMARY KEY);");
            createdDummySaga = true;
        }

        try
        {
            var recordingPg = new RecordingPostgresFactoryWrapper(shouldSucceed: true);
            var bootstrapState = new AccountSchemaBootstrapState();
            var services = new ServiceCollection();
            services.AddSingleton<IPostgresFactoryWrapper>(recordingPg);
            await using ServiceProvider sp = services.BuildServiceProvider();

            var hostingApp = new AccountHostingApp(
                NullLogger<AccountHostingApp>.Instance,
                sp.GetRequiredService<IServiceScopeFactory>(),
                bootstrapState);

            await hostingApp.StartAsync(CancellationToken.None);

            Assert.True(bootstrapState.IsReady);
            NpOnDbExecuteCommand executed = Assert.Single(recordingPg.ExecutedCommands);
            Assert.Contains("BEGIN;", executed.CommandText, StringComparison.Ordinal);
            Assert.Contains("SELECT pg_advisory_xact_lock(7031001001);", executed.CommandText, StringComparison.Ordinal);
            Assert.Contains("COMMIT;", executed.CommandText, StringComparison.Ordinal);
            Assert.Contains("acc_srv_account", executed.CommandText, StringComparison.Ordinal);
            Assert.Contains("saga_outbox", executed.CommandText, StringComparison.Ordinal);

            // Failure must mark state unready and throw so startupProbe retries
            var failingPg = new RecordingPostgresFactoryWrapper(shouldSucceed: false);
            var failingState = new AccountSchemaBootstrapState();
            var failingServices = new ServiceCollection();
            failingServices.AddSingleton<IPostgresFactoryWrapper>(failingPg);
            await using ServiceProvider failingSp = failingServices.BuildServiceProvider();

            var failingHost = new AccountHostingApp(
                NullLogger<AccountHostingApp>.Instance,
                failingSp.GetRequiredService<IServiceScopeFactory>(),
                failingState);

            await Assert.ThrowsAsync<InvalidOperationException>(() => failingHost.StartAsync(CancellationToken.None));
            Assert.False(failingState.IsReady);
        }
        finally
        {
            if (createdDummySaga && File.Exists(sagaFile))
                File.Delete(sagaFile);
        }
    }

    [Fact]
    public async Task R2_1_AddOrChangePermissionException_UsesLock_BumpsAccountVersion_AndEmitsFullOverrideMap()
    {
        var store = new InMemoryPermStore();
        Guid accountId = IndexerMode.CreateGuidV7();
        string accountIdStr = accountId.ToString("D");

        store.Accounts[accountIdStr] = new AccountRModel
        {
            Id = accountId,
            UserName = "perm_lock_user",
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
        // Pre-existing surviving exception that must remain in full override map
        store.Exceptions[accountIdStr] =
        [
            new AccountPermissionExceptionRModel
            {
                AccountId = accountId,
                ControllerCode = "NpOn.SSO.AccountInfo.GetAccountInfo",
                AccessPermission = EPermissionAccessController.Disable
            }
        ];

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        long initialCatalogVer = await redisRepo.GetPermissionCatalogVersion();

        var capturing = new CapturingSagaStrategy();
        var runtimeCtx = new SagaRuntimeContext(
            null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);
        var pg = new InMemoryPostgresFactoryWrapper();
        var svc = new AccountPermissionService(
            new InMemoryAuthAdapter(store),
            new InMemoryPermAdapter(store),
            redisRepo,
            new InMemoryGroupAdapter(),
            pg,
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        CommonResponse<bool> res = await svc.AddOrChangeAccountPermissionException(
        [
            new AccountPermissionExceptionAddOrChangeCommand
            {
                AccountId = accountId,
                ControllerCode = "NpOn.SSO.Account.Restricted",
                AccessPermission = EPermissionAccessController.Enable
            }
        ]);

        Assert.True(res.Status, res.Message);
        Assert.True(res.Data);

        // Lock key enforced
        Assert.Contains(capturing.Plans, p => p.AdvisoryLockKeys.Contains($"acc_perm_exc:{accountIdStr}", StringComparer.Ordinal));

        // Outbox event carries bumped PermissionVersion, IsFullAccountOverrideMap=true, and BOTH overrides
        SagaOutboxEvent outbox = Assert.Single(capturing.OutboxEvents, e => e.EventType == nameof(PermissionUpdatedEvent));
        PermissionUpdatedEvent? ev = JsonMode.FromJson<PermissionUpdatedEvent>(outbox.PayloadJson);
        Assert.NotNull(ev);
        Assert.True(ev!.IsFullAccountOverrideMap);
        Assert.True(ev.PermissionVersion > initialCatalogVer);
        Assert.NotNull(ev.PermissionOverrides);
        Assert.Equal(2, ev.PermissionOverrides!.Count);
        Assert.True(ev.PermissionOverrides["NpOn.SSO.Account.Restricted"]);
        Assert.False(ev.PermissionOverrides["NpOn.SSO.AccountInfo.GetAccountInfo"]);

        // Post-commit Redis state MUST NOT be deleted and MUST preserve bumped PermissionVersion
        AccountPermissionExceptionCacheState? cached = await redisRepo.GetAccountPermissionState(accountIdStr);
        Assert.NotNull(cached);
        Assert.Equal(ev.PermissionVersion, cached!.PermissionVersion);
    }

    [Fact]
    public async Task R2_2_AccountAuthSnapshotStore_ColdStartRedis_FallsBackToPostgresAndBackfills()
    {
        var store = new InMemoryPermStore();
        Guid activeAcc = IndexerMode.CreateGuidV7();
        Guid disabledAcc = IndexerMode.CreateGuidV7();

        store.Accounts[activeAcc.ToString("D")] = new AccountRModel
        {
            Id = activeAcc,
            UserName = "active_u",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };
        store.Accounts[disabledAcc.ToString("D")] = new AccountRModel
        {
            Id = disabledAcc,
            UserName = "disabled_u",
            Status = EAccountStatus.Locked,
            Permission = EPermission.User
        };
        store.Exceptions[activeAcc.ToString("D")] =
        [
            new AccountPermissionExceptionRModel
            {
                AccountId = activeAcc,
                ControllerCode = "NpOn.SSO.Account.ChangePassword",
                AccessPermission = EPermissionAccessController.Enable
            }
        ];

        var permAdapter = new InMemoryPermAdapter(store);
        var authAdapter = new InMemoryAuthAdapter(store);
        var coldRedis = new ColdStartTestRedisFactoryWrapper();
        var redisRepo = new AccountTokenAndPermissionRedisRepository(coldRedis);
        var snapshotStore = new AccountAuthSnapshotStore(
            redisRepo,
            permAdapter,
            authAdapter,
            NullLogger<AccountAuthSnapshotStore>.Instance);

        EdgeAuthSnapshotRModel snap1 = await snapshotStore.GetSnapshotAsync();
        Assert.Equal(1, permAdapter.GetAllActiveCalls);
        Assert.Equal(1, authAdapter.GetDisabledIdsCalls);
        Assert.Contains(disabledAcc.ToString("D"), snap1.DisabledAccountIds);
        EdgeAuthPermissionOverrideRModel? ovr = Assert.Single(snap1.PermissionOverrides);
        Assert.Equal(activeAcc.ToString("D"), ovr.AccountId);
        Assert.True(ovr.Overrides["NpOn.SSO.Account.ChangePassword"]);
        Assert.True(snap1.CatalogVersion > 1_000_000_000_000L);
        Assert.True(snap1.SnapshotSequence >= 1L);

        // Second read must hit Redis primitives without re-querying Postgres
        EdgeAuthSnapshotRModel snap2 = await snapshotStore.GetSnapshotAsync();
        Assert.Equal(1, permAdapter.GetAllActiveCalls);
        Assert.Equal(1, authAdapter.GetDisabledIdsCalls);
        Assert.True(snap2.SnapshotSequence > snap1.SnapshotSequence);
    }

    [Fact]
    public void R2_4_AsymmetricJwtTokenIssuer_DualKeyJwks_EmitsCurrentAndPreviousKeys()
    {
        using var ecdsa1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ecdsa2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string currentPem = ecdsa1.ExportECPrivateKeyPem();
        string prevPublicPem = ecdsa2.ExportSubjectPublicKeyInfoPem();

        var opts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            KeyId = "key-current",
            PrivateKeyPem = currentPem,
            PreviousPublicKeyPem = prevPublicPem,
            PreviousKeyId = "key-prev",
            AllowEphemeralDevKey = false
        };

        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(opts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Production"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var jwks = new JsonWebKeySet(issuer.GetJwksJson());
        IList<SecurityKey> keys = jwks.GetSigningKeys();
        Assert.Equal(2, keys.Count);
        Assert.Contains(keys, k => k.KeyId == "key-current");
        Assert.Contains(keys, k => k.KeyId == "key-prev");
    }

    [Fact]
    public async Task R3_SyncPermissionWithController_FastSkip_AdditiveNoBump_AndBitmaskReconcile()
    {
        var store = new InMemoryPermStore();
        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var capturing = new CapturingSagaStrategy();
        var runtimeCtx = new SagaRuntimeContext(
            null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);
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

        // 1. Initial sync -> merges 1 row, does NOT bump CatalogVersion (no existing bitmask changed)
        var initialBatch = new PermissionCatalogSyncService().BuildCatalogBatch(
            "NpOn.TestHost",
            typeof(M4SecurityAndCatalogSyncTests).Assembly);
        // Use explicit deterministic commands for controlled testing
        var cmd1 = new AccountPermissionControllerAddOrChangeCommand
        {
            HostCode = "NpOn.TestHost",
            ControllerName = "NpOn.TestHost.Orders.Create",
            Permission = EPermission.User | EPermission.Administrator,
            Description = "v1"
        };
        Guid v1 = PermissionCatalogSyncService.ComputeDeterministicVersionId(
        [
            new PermissionCatalogEntry
            {
                HostCode = "NpOn.TestHost",
                Code = cmd1.Code,
                Permission = (long)cmd1.Permission,
                Description = cmd1.Description
            }
        ]);
        cmd1 = cmd1 with { VersionId = v1 };

        Assert.True((await svc.SyncPermissionWithController([cmd1])).Data);
        store.Controllers[cmd1.Code] = new AccountPermissionControllerRModel
        {
            HostCode = cmd1.HostCode,
            VersionId = v1,
            Code = cmd1.Code,
            Permission = cmd1.Permission,
            Description = cmd1.Description
        };
        Assert.Single(capturing.Plans);
        Assert.Empty(capturing.OutboxEvents);
        Assert.Empty(permAdapter.ReconciledCodes);
        Assert.Equal(0, permAdapter.DeleteOldVersionCalls);
        Assert.Equal(0, permAdapter.DeleteOrphanedCalls);

        // 2. Restart with identical batch -> Fast Skip! Zero saga commits!
        Assert.True((await svc.SyncPermissionWithController([cmd1])).Data);
        Assert.Single(capturing.Plans);

        // 3. Purely additive route -> merges new/updated rows, ZERO CatalogVersion bump, ZERO Reconcile!
        var cmd2 = new AccountPermissionControllerAddOrChangeCommand
        {
            HostCode = "NpOn.TestHost",
            ControllerName = "NpOn.TestHost.Orders.List",
            Permission = EPermission.User,
            Description = "list"
        };
        Guid v2 = PermissionCatalogSyncService.ComputeDeterministicVersionId(
        [
            new PermissionCatalogEntry { HostCode = "NpOn.TestHost", Code = cmd1.Code, Permission = (long)cmd1.Permission, Description = cmd1.Description },
            new PermissionCatalogEntry { HostCode = "NpOn.TestHost", Code = cmd2.Code, Permission = (long)cmd2.Permission, Description = cmd2.Description }
        ]);
        Assert.True((await svc.SyncPermissionWithController([cmd1 with { VersionId = v2 }, cmd2 with { VersionId = v2 }])).Data);
        store.Controllers[cmd1.Code] = store.Controllers[cmd1.Code] with { VersionId = v2 };
        store.Controllers[cmd2.Code] = new AccountPermissionControllerRModel
        {
            HostCode = cmd2.HostCode,
            VersionId = v2,
            Code = cmd2.Code,
            Permission = cmd2.Permission,
            Description = cmd2.Description
        };
        Assert.Equal(2, capturing.Plans.Count);
        Assert.Empty(capturing.OutboxEvents);
        Assert.Empty(permAdapter.ReconciledCodes);

        // 4. Bitmask change on existing route -> bumps CatalogVersion, emits CatalogBump event, reconciles ONLY changed code!
        var cmd1BitmaskChanged = cmd1 with { Permission = EPermission.Administrator };
        Guid v3 = PermissionCatalogSyncService.ComputeDeterministicVersionId(
        [
            new PermissionCatalogEntry { HostCode = "NpOn.TestHost", Code = cmd1BitmaskChanged.Code, Permission = (long)cmd1BitmaskChanged.Permission, Description = cmd1BitmaskChanged.Description },
            new PermissionCatalogEntry { HostCode = "NpOn.TestHost", Code = cmd2.Code, Permission = (long)cmd2.Permission, Description = cmd2.Description }
        ]);
        Assert.True((await svc.SyncPermissionWithController([cmd1BitmaskChanged with { VersionId = v3 }, cmd2 with { VersionId = v3 }])).Data);
        Assert.Equal(3, capturing.Plans.Count);
        Assert.Single(capturing.OutboxEvents);
        Assert.Equal([cmd1.Code], permAdapter.ReconciledCodes.ToArray());
        Assert.Equal(0, permAdapter.DeleteOldVersionCalls);
        Assert.Equal(0, permAdapter.DeleteOrphanedCalls);
    }

    [Fact]
    public void R3_EndpointMatrix_And_CatalogDiscovery_MatchSpecAcrossAllThreeServices()
    {
        var syncService = new PermissionCatalogSyncService();

        // 1. NpOn.SSO discovery (thin gateway only — explicit host-agnostic logical capability codes)
        PermissionCatalogSyncBatch ssoBatch = syncService.BuildCatalogBatch(typeof(AccountController).Assembly);
        Assert.Equal("NpOn.SSO", ssoBatch.HostCode);
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountStatusChange && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountPasswordChange && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountPermissionManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountPermissionManageMany && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountInfoRead && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountInfoManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountAddressManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountGroupManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountGroupCopy && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(ssoBatch.Entries, e => e.Code == AccountPermissionCodes.AccountGroupDelete && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.DoesNotContain(ssoBatch.Entries, e => e.Code.Contains(".Login", StringComparison.Ordinal) || e.Code.Contains(".Signup", StringComparison.Ordinal) || e.Code.Contains(".RefreshToken", StringComparison.Ordinal) || e.Code.Contains(".Logout", StringComparison.Ordinal));

        // 2. AccountService discovery — MUST publish IDENTICAL logical capability codes for every matching SSO capability!
        PermissionCatalogSyncBatch acctBatch = syncService.BuildCatalogBatch(typeof(AuthenticationService).Assembly);
        Assert.Equal("NpOn.AccountService", acctBatch.HostCode);
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountStatusChange && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountPasswordChange && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountPermissionManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountPermissionManageMany && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountPermissionRead && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountInfoRead && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountInfoReadMany && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountInfoManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountAddressManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountGroupManage && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountGroupCopy && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountGroupDelete && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));
        Assert.Contains(acctBatch.Entries, e => e.Code == AccountPermissionCodes.AccountGroupSearch && e.Permission == (long)(EPermission.SystemAdministrator | EPermission.Administrator | EPermission.User));

        // Every SSO catalog entry must exist with matching code & mask on AccountService (zero dual-layer mismatch).
        var acctByCode = acctBatch.Entries.ToDictionary(e => e.Code, StringComparer.OrdinalIgnoreCase);
        foreach (PermissionCatalogEntry ssoEntry in ssoBatch.Entries)
        {
            Assert.True(acctByCode.TryGetValue(ssoEntry.Code, out PermissionCatalogEntry? acctEntry),
                $"SSO logical capability '{ssoEntry.Code}' has no matching entry in AccountService.");
            Assert.Equal(ssoEntry.Permission, acctEntry!.Permission);
            Assert.Equal(ssoEntry.RequiredPermission, acctEntry.RequiredPermission);
        }

        // InterServiceOnly & AllowAnonymous & Logout MUST be excluded from permission catalog
        Assert.DoesNotContain(acctBatch.Entries, e => e.Code.Contains("GetEdgeAuthSnapshotAsync", StringComparison.Ordinal));
        Assert.DoesNotContain(acctBatch.Entries, e => e.Code.Contains("SyncPermissionWithController", StringComparison.Ordinal));
        Assert.DoesNotContain(acctBatch.Entries, e => e.Code.Contains("ClearOldControllersVersion", StringComparison.Ordinal));
        Assert.DoesNotContain(acctBatch.Entries, e => e.Code.Contains("LogOut", StringComparison.Ordinal));

        // 3. Verify [InterServiceOnly] and [AllowAnonymous] attributes directly
        Assert.NotNull(typeof(AuthenticationService).GetMethod(nameof(AuthenticationService.GetEdgeAuthSnapshotAsync))!.GetCustomAttribute<InterServiceOnlyAttribute>());
        Assert.NotNull(typeof(AuthenticationService).GetMethod(nameof(AuthenticationService.Signup))!.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(typeof(AccountPermissionService).GetMethod(nameof(AccountPermissionService.SyncPermissionWithController))!.GetCustomAttribute<InterServiceOnlyAttribute>());
        Assert.NotNull(typeof(TrackerLogService).GetMethod(nameof(TrackerLogService.PushLogs))!.GetCustomAttribute<InterServiceOnlyAttribute>());
    }

    [Fact]
    public async Task R2_1_ChangeAccountStatus_And_ChangeBasePermission_HealAndEmitFullOverrides()
    {
        var store = new InMemoryPermStore();
        Guid accountId = IndexerMode.CreateGuidV7();
        string accountIdStr = accountId.ToString("D");

        store.Accounts[accountIdStr] = new AccountRModel
        {
            Id = accountId,
            UserName = "heal_user",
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
        store.Exceptions[accountIdStr] =
        [
            new AccountPermissionExceptionRModel
            {
                AccountId = accountId,
                ControllerCode = "NpOn.SSO.Account.Restricted",
                AccessPermission = EPermissionAccessController.Enable
            }
        ];

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var capturing = new CapturingSagaStrategy();
        var runtimeCtx = new SagaRuntimeContext(
            null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);
        var pg = new InMemoryPostgresFactoryWrapper();

        var permSvc = new AccountPermissionService(
            new InMemoryAuthAdapter(store),
            new InMemoryPermAdapter(store),
            redisRepo,
            new InMemoryGroupAdapter(),
            pg,
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        var jwtOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            AllowEphemeralDevKey = true
        };
        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(jwtOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var authSvc = new AuthenticationService(
            pg,
            new InMemoryAuthAdapter(store),
            permSvc,
            redisRepo,
            issuer,
            Options.Create(jwtOpts),
            NullLogger<AuthenticationService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        // 1. ChangeAccountStatus -> heals Redis permission state instead of deleting it
        CommonResponse<bool> statusRes = await authSvc.ChangeAccountStatus(new AccountSetStatusCommand
        {
            AccountId = accountId,
            AccountStatus = EAccountStatus.Locked
        });
        Assert.True(statusRes.Status, statusRes.Message);
        AccountPermissionExceptionCacheState? cachedAfterLock = await redisRepo.GetAccountPermissionState(accountIdStr);
        Assert.NotNull(cachedAfterLock);
        Assert.Single(cachedAfterLock!.Exceptions);

        // 2. ChangeAccountBasePermissionAsync to Administrator -> old Enable exception becomes redundant -> deleted & emitted as empty full map!
        CommonResponse<bool> basePermRes = await permSvc.ChangeAccountBasePermissionAsync(accountId, EPermission.Administrator);
        Assert.True(basePermRes.Status, basePermRes.Message);
        SagaOutboxEvent permEvt = Assert.Single(capturing.OutboxEvents, e => e.EventType == nameof(PermissionUpdatedEvent));
        PermissionUpdatedEvent? payload = JsonMode.FromJson<PermissionUpdatedEvent>(permEvt.PayloadJson);
        Assert.NotNull(payload);
        Assert.True(payload!.IsFullAccountOverrideMap);
        Assert.Empty(payload.PermissionOverrides!);
    }

    [Fact]
    public async Task R2_3_TokenValidationMiddleware_EndpointWithoutPermissionController_Returns401OnStalePermVer()
    {
        var issuerOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            AllowEphemeralDevKey = true
        };
        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(issuerOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var jwks = new JsonWebKeySet(issuer.GetJwksJson());
        var edgeOpts = Options.Create(new EdgeSecurityOptions
        {
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            FailClosedOnStoreOutage = true,
            MaxStaleWindowSeconds = 60
        });

        using var jwksProvider = new JwksKeyProvider(null, new EmptyHttpClientFactory(), NullLogger<JwksKeyProvider>.Instance);
        jwksProvider.UpdateKeys(jwks.GetSigningKeys());

        var revocationCache = new InMemoryTokenRevocationCache(edgeOpts);
        var evaluator = new FailClosedEdgePermissionEvaluator();

        Guid accId = IndexerMode.CreateGuidV7();
        IssuedJwtToken oldToken = issuer.IssueToken(
            new AccountRModel { Id = accId, UserName = "stale_u", Permission = EPermission.User },
            EAuthentication.WebApp,
            ELoginType.Default,
            permissionVersion: 5L);

        var snapshot = new EdgeAuthSnapshotModel
        {
            CatalogVersion = 10L,
            GeneratedUtc = DateTime.UtcNow
        };
        await revocationCache.ApplySnapshotAsync(snapshot);
        await evaluator.ApplyPermissionSnapshotAsync(snapshot);

        bool nextCalled = false;
        var middleware = new NpOn.Security.Jwt.Middlewares.TokenValidationMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            revocationCache,
            edgeOpts,
            permissionEvaluator: evaluator);

        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Request.Path = "/api/Account/Logout";
        ctx.Request.Headers["Authorization"] = $"Bearer {oldToken.AccessToken}";
        var contextSvc = new ContextService(
            NullLogger<ContextService>.Instance,
            new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = ctx },
            jwksProvider,
            edgeOpts);

        await middleware.InvokeAsync(ctx, contextSvc);

        Assert.False(nextCalled);
        Assert.Equal(Microsoft.AspNetCore.Http.StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
        Assert.Equal(
            NpOn.Security.Jwt.Middlewares.TokenValidationMiddleware.StalePermissionVersionWwwAuthenticate,
            ctx.Response.Headers["WWW-Authenticate"].ToString());
    }

    [Fact]
    public async Task R2_1_ConcurrentAddOrChangePermissionException_SameAccount_PreservesBothOverridesEndToEnd()
    {
        var store = new InMemoryPermStore();
        Guid accountId = IndexerMode.CreateGuidV7();
        string accountIdStr = accountId.ToString("D");

        store.Accounts[accountIdStr] = new AccountRModel
        {
            Id = accountId,
            UserName = "concurrent_perm_user",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };

        store.Controllers["NpOn.SSO.Account.Alpha"] = new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.SSO",
            Code = "NpOn.SSO.Account.Alpha",
            Permission = EPermission.Administrator
        };
        store.Controllers["NpOn.SSO.Account.Beta"] = new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.SSO",
            Code = "NpOn.SSO.Account.Beta",
            Permission = EPermission.Administrator
        };

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var capturing = new PersistingCapturingSagaStrategy(store);
        var runtimeCtx = new SagaRuntimeContext(
            null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);
        var pg = new InMemoryPostgresFactoryWrapper();
        var svc = new AccountPermissionService(
            new InMemoryAuthAdapter(store),
            new AsyncDelayedInMemoryPermAdapter(store, delayMs: 25),
            redisRepo,
            new InMemoryGroupAdapter(),
            pg,
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        Task<CommonResponse<bool>> t1 = svc.AddOrChangeAccountPermissionException(
        [
            new AccountPermissionExceptionAddOrChangeCommand
            {
                AccountId = accountId,
                ControllerCode = "NpOn.SSO.Account.Alpha",
                AccessPermission = EPermissionAccessController.Enable
            }
        ]);
        Task<CommonResponse<bool>> t2 = svc.AddOrChangeAccountPermissionException(
        [
            new AccountPermissionExceptionAddOrChangeCommand
            {
                AccountId = accountId,
                ControllerCode = "NpOn.SSO.Account.Beta",
                AccessPermission = EPermissionAccessController.Enable
            }
        ]);

        CommonResponse<bool>[] results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.True(r.Status, r.Message));

        // Both exceptions must survive in Postgres AND in Redis AND in Edge L1 evaluator!
        List<AccountPermissionExceptionRModel> persisted = store.Exceptions[accountIdStr];
        Assert.Equal(2, persisted.Count);
        Assert.Contains(persisted, e => e.ControllerCode == "NpOn.SSO.Account.Alpha");
        Assert.Contains(persisted, e => e.ControllerCode == "NpOn.SSO.Account.Beta");

        var evaluator = new FailClosedEdgePermissionEvaluator();
        var subscriber = new EdgeAuthInvalidationSubscriber(new InMemoryTokenRevocationCache(), evaluator);

        // Apply all outbox events in order (or out of order - highest PermissionVersion wins)
        List<PermissionUpdatedEvent> events = capturing.OutboxEvents
            .Select(e => JsonMode.FromJson<PermissionUpdatedEvent>(e.PayloadJson)!)
            .OrderBy(e => e.PermissionVersion)
            .ToList();
        Assert.Equal(2, events.Count);
        foreach (PermissionUpdatedEvent ev in events)
        {
            await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
            {
                EventId = ev.EventId,
                EventType = EdgeAuthInvalidationType.PermissionUpdated,
                AccountId = accountIdStr,
                PermissionVersion = ev.PermissionVersion,
                CatalogVersion = ev.CatalogVersion,
                PermissionOverrides = ev.PermissionOverrides,
                IsFullAccountOverrideMap = ev.IsFullAccountOverrideMap,
                OccurredUtc = ev.OccurredUtc
            });
        }

        long latestVer = events[^1].PermissionVersion;
        Assert.True(await evaluator.IsAuthorizedAsync(accountIdStr, (long)EPermission.User, (long)EPermission.Administrator, "NpOn.SSO.Account.Alpha", latestVer));
        Assert.True(await evaluator.IsAuthorizedAsync(accountIdStr, (long)EPermission.User, (long)EPermission.Administrator, "NpOn.SSO.Account.Beta", latestVer));
    }

    [Fact]
    public async Task R3_SyncPermissionWithController_BitmaskReconcile_ClearsReconciledOverridesFromRedisSnapshot()
    {
        var store = new InMemoryPermStore();
        Guid accountId = IndexerMode.CreateGuidV7();
        string accountIdStr = accountId.ToString("D");

        store.Accounts[accountIdStr] = new AccountRModel
        {
            Id = accountId,
            UserName = "reconcile_user",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };

        const string routeCode = "NpOn.TestHost.Orders.Create";
        store.Controllers[routeCode] = new AccountPermissionControllerRModel
        {
            HostCode = "NpOn.TestHost",
            VersionId = Guid.CreateVersion7(),
            Code = routeCode,
            Permission = EPermission.Administrator
        };
        store.Exceptions[accountIdStr] =
        [
            new AccountPermissionExceptionRModel
            {
                AccountId = accountId,
                ControllerCode = routeCode,
                AccessPermission = EPermissionAccessController.Enable
            }
        ];

        var redis = new ColdStartTestRedisFactoryWrapper();
        var redisRepo = new AccountTokenAndPermissionRedisRepository(redis);
        var permAdapter = new ReconcilingInMemoryPermAdapter(store);
        var capturing = new PersistingCapturingSagaStrategy(store);
        var runtimeCtx = new SagaRuntimeContext(
            null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);
        var pg = new InMemoryPostgresFactoryWrapper();

        var svc = new AccountPermissionService(
            new InMemoryAuthAdapter(store),
            permAdapter,
            redisRepo,
            new InMemoryGroupAdapter(),
            pg,
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        // Seed Redis with the pre-reconcile override
        await svc.HealAndRefreshPermissionState(accountIdStr);
        EdgeAuthSnapshotRModel beforeSnap = await redisRepo.BuildEdgeAuthSnapshotAsync();
        Assert.Contains(beforeSnap.PermissionOverrides, o => o.AccountId == accountIdStr && o.Overrides.ContainsKey(routeCode));

        // Now change bitmask to include EPermission.User -> Enable override becomes redundant -> Reconcile deletes it in DB and heals Redis!
        Guid nextVersionId = Guid.CreateVersion7();
        var syncRes = await svc.SyncPermissionWithController(
        [
            new AccountPermissionControllerAddOrChangeCommand
            {
                HostCode = "NpOn.TestHost",
                VersionId = nextVersionId,
                ControllerName = routeCode,
                Permission = EPermission.User | EPermission.Administrator
            }
        ]);

        Assert.True(syncRes.Status && syncRes.Data);
        Assert.Empty(store.Exceptions[accountIdStr]);

        EdgeAuthSnapshotRModel afterSnap = await redisRepo.BuildEdgeAuthSnapshotAsync();
        EdgeAuthPermissionOverrideRModel? afterOvr = afterSnap.PermissionOverrides
            .FirstOrDefault(o => string.Equals(o.AccountId, accountIdStr, StringComparison.OrdinalIgnoreCase));
        Assert.True(afterOvr == null || afterOvr.Overrides.Count == 0);
    }

    [Fact]
    public async Task R2_AddOrChangeManyAccountPermissionException_DuplicateControllerCodes_ReturnsFailure()
    {
        var store = new InMemoryPermStore();
        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var capturing = new CapturingSagaStrategy();
        var runtimeCtx = new SagaRuntimeContext(
            null, null, null, null, new NpOnSagaCoreOptions(), null, capturing);

        var svc = new AccountPermissionService(
            new InMemoryAuthAdapter(store),
            new InMemoryPermAdapter(store),
            redisRepo,
            new InMemoryGroupAdapter(),
            new InMemoryPostgresFactoryWrapper(),
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        CommonResponse<bool> res = await svc.AddOrChangeManyAccountPermissionException(
            new AccountPermissionExceptionAddOrChangeManyCommand
            {
                AccountIds = [IndexerMode.CreateGuidV7()],
                ControllerComponents =
                [
                    new AccountPermissionExceptionAddOrChangeManyControllerCodeCommand
                    {
                        ControllerCode = "NpOn.SSO.Account.ChangePassword",
                        AccessPermission = EPermissionAccessController.Enable
                    },
                    new AccountPermissionExceptionAddOrChangeManyControllerCodeCommand
                    {
                        ControllerCode = "npon.sso.account.changepassword",
                        AccessPermission = EPermissionAccessController.Disable
                    }
                ]
            });

        Assert.False(res.Status);
        Assert.Contains("Duplicated", res.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(capturing.Plans);
    }

    [Fact]
    public async Task R2_EdgeAuthOutboxPublisher_RefreshesOccurredUtcAtPublishTime_PreventsSnapshotRaceDrop()
    {
        DateTime preCommitOccurredUtc = DateTime.UtcNow.AddSeconds(-5);
        Guid accountId = IndexerMode.CreateGuidV7();

        var disabledEvent = new AccountDisabledEvent
        {
            EventId = IndexerMode.CreateGuidV7(),
            AccountId = accountId,
            Status = EAccountStatus.Locked,
            IsDisabled = true,
            OccurredUtc = preCommitOccurredUtc
        };

        var outboxRecord = new SagaOutboxRecord
        {
            OutboxId = 1,
            SagaId = accountId,
            EntityType = nameof(AccountDisabledEvent),
            EntityKey = accountId.ToString("D"),
            EventType = nameof(AccountDisabledEvent),
            PayloadJson = JsonMode.ToJson(disabledEvent)
        };

        // Snapshot taken BEFORE publish must NOT reject the event published later
        var revocationCache = new InMemoryTokenRevocationCache();
        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            DisabledAccountIds = [],
            GeneratedUtc = DateTime.UtcNow.AddSeconds(-1),
            SnapshotSequence = 1
        });

        await Task.Delay(20);
        EdgeAuthInvalidationEvent? outbound = EdgeAuthOutboxPublisher.BuildEdgeEventFromOutboxRecord(outboxRecord);
        Assert.NotNull(outbound);
        Assert.True(outbound!.OccurredUtc > preCommitOccurredUtc);

        var subscriber = new EdgeAuthInvalidationSubscriber(revocationCache, new FailClosedEdgePermissionEvaluator());
        await subscriber.HandleInvalidationAsync(outbound);

        Assert.True(await revocationCache.IsAccountDisabledAsync(accountId.ToString("D")));
    }

    private sealed class PersistingCapturingSagaStrategy(InMemoryPermStore store) : ISagaPostgresMergeStrategy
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
                foreach (BaseDomain domain in op.Domains)
                {
                    if (domain is AccountPermissionException exc)
                    {
                        string accId = exc.AccountId.ToString("D");
                        var list = store.Exceptions.GetOrAdd(accId, static _ => []);
                        if (op.Action == ERepositoryAction.Merge || op.Action == ERepositoryAction.Add || op.Action == ERepositoryAction.Update)
                        {
                            list.RemoveAll(x => string.Equals(x.ControllerCode, exc.ControllerCode, StringComparison.OrdinalIgnoreCase));
                            list.Add(new AccountPermissionExceptionRModel
                            {
                                AccountId = exc.AccountId,
                                ControllerCode = exc.ControllerCode,
                                AccessPermission = exc.AccessPermission
                            });
                        }
                        else if (op.Action == ERepositoryAction.Delete)
                        {
                            list.RemoveAll(x => string.Equals(x.ControllerCode, exc.ControllerCode, StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    else if (domain is AccountPermissionController ctrl &&
                             (op.Action == ERepositoryAction.Merge || op.Action == ERepositoryAction.Add || op.Action == ERepositoryAction.Update))
                    {
                        store.Controllers[ctrl.Code] = new AccountPermissionControllerRModel
                        {
                            HostCode = ctrl.HostCode,
                            VersionId = ctrl.VersionId,
                            Code = ctrl.Code,
                            Permission = ctrl.Permission,
                            RequiredPermission = ctrl.RequiredPermission,
                            Description = ctrl.Description
                        };
                    }
                }
            }

            return Task.FromResult(new SagaCommitResult
            {
                Succeeded = true,
                OutboxInsertedCount = plan.ExplicitOutboxEvents.Count
            });
        }
    }

    private sealed class AsyncDelayedInMemoryPermAdapter(InMemoryPermStore store, int delayMs) : IAccountPermissionStorageAdapter
    {
        public async Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId)
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            return (store.Exceptions.GetValueOrDefault(accountId) ?? []).ToList();
        }

        public Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId) => Task.FromResult(true);
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountIdAndControllerCodes(string accountId, string[] controllerCodes) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>([]);
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByCodes(string[]? codes) =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(
                (codes ?? []).Select(c => store.Controllers.GetValueOrDefault(c)).Where(c => c != null).Cast<AccountPermissionControllerRModel>().ToList());
        public Task<bool> AccountPermissionExceptionDeleteOrphaned() => Task.FromResult(true);
        public Task<bool> AccountPermissionExceptionsReconcileByControllerCodes(string[] controllerCodes) => Task.FromResult(true);
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetAllActive() =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.Values.SelectMany(x => x).ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetAll() =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(store.Controllers.Values.ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByHostCode(string hostCode) =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(
                store.Controllers.Values.Where(c => string.Equals(c.HostCode, hostCode, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private sealed class ReconcilingInMemoryPermAdapter(InMemoryPermStore store) : IAccountPermissionStorageAdapter
    {
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>((store.Exceptions.GetValueOrDefault(accountId) ?? []).ToList());

        public Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId) => Task.FromResult(true);
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountIdAndControllerCodes(string accountId, string[] controllerCodes) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>([]);
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByCodes(string[]? codes) =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(
                (codes ?? []).Select(c => store.Controllers.GetValueOrDefault(c)).Where(c => c != null).Cast<AccountPermissionControllerRModel>().ToList());
        public Task<bool> AccountPermissionExceptionDeleteOrphaned() => Task.FromResult(true);

        public Task<bool> AccountPermissionExceptionsReconcileByControllerCodes(string[] controllerCodes)
        {
            var codeSet = new HashSet<string>(controllerCodes, StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in store.Exceptions)
            {
                if (!store.Accounts.TryGetValue(kvp.Key, out var acc))
                    continue;
                long mask = acc.Permission is { } p ? (long)p : 0L;
                kvp.Value.RemoveAll(exc =>
                {
                    if (!codeSet.Contains(exc.ControllerCode))
                        return false;
                    if (!store.Controllers.TryGetValue(exc.ControllerCode, out var ctrl))
                        return true;
                    bool hasBase = AccountPermissionService.HasEffectiveBasePermission(mask, ctrl.Permission, ctrl.RequiredPermission);
                    return (hasBase && exc.AccessPermission == EPermissionAccessController.Enable) ||
                           (!hasBase && exc.AccessPermission == EPermissionAccessController.Disable);
                });
            }
            return Task.FromResult(true);
        }

        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetAllActive() =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.Values.SelectMany(x => x).ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetAll() =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(store.Controllers.Values.ToList());
        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByHostCode(string hostCode) =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(
                store.Controllers.Values.Where(c => string.Equals(c.HostCode, hostCode, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private sealed class RecordingPostgresFactoryWrapper(bool shouldSucceed) : IPostgresFactoryWrapper
    {
        public List<NpOnDbExecuteCommand> ExecutedCommands { get; } = [];
        public string? FactoryOptionCode => "recording-pg";
        public EDb GetDbType() => EDb.Postgres;

        private INpOnWrapperResult Result()
        {
            var r = new NpOnWrapperResult();
            if (shouldSucceed) r.SetSuccess();
            else r.SetFail("Simulated PG failure");
            return r;
        }

        public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand)
        {
            ExecutedCommands.Add(npOnExecuteCommand);
            return Task.FromResult<INpOnWrapperResult?>(Result());
        }

        public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Task.FromResult(new List<T>());
        public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Task.FromResult(new List<T>());
        public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) => Task.FromResult<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?>(new());
        public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain => new NpOnDbCommand(EDb.Postgres, "-- rec");
        public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Result());
        public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Result());
    }

    private sealed class CapturingSagaStrategy : ISagaPostgresMergeStrategy
    {
        public List<SagaTransactionExecutionPlan> Plans { get; } = [];
        public List<SagaOutboxEvent> OutboxEvents { get; } = [];

        public bool CanHandle(IBulkCapableFactoryWrapper repository) => true;

        public Task<SagaCommitResult> CommitAsync(SagaTransactionExecutionPlan plan, CancellationToken cancellationToken = default)
        {
            Plans.Add(plan);
            OutboxEvents.AddRange(plan.ExplicitOutboxEvents);
            return Task.FromResult(new SagaCommitResult
            {
                Succeeded = true,
                OutboxInsertedCount = plan.ExplicitOutboxEvents.Count
            });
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
        public int GetDisabledIdsCalls { get; private set; }
        public Task<List<AccountRModel>?> AccountGetByNumberPhoneOrEmailOrUsername(string p, string e, string u) => Task.FromResult<List<AccountRModel>?>([]);
        public Task<AccountRModel?> AccountGetByUsernameAndPassword(string u, string p) => Task.FromResult<AccountRModel?>(null);
        public Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string rt) => Task.FromResult<List<AccountLoginRModel>?>([]);
        public Task<AccountRModel?> AccountGetById(string accountId) => Task.FromResult(store.Accounts.GetValueOrDefault(accountId));
        public Task<List<AccountRModel>?> AccountGetByIds(string[]? ids) =>
            Task.FromResult<List<AccountRModel>?>((ids ?? []).Select(id => store.Accounts.GetValueOrDefault(id)).Where(x => x != null).Cast<AccountRModel>().ToList());
        public Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sid) => Task.FromResult<AccountLoginRModel?>(null);
        public Task<List<AccountRModel>?> AccountGetDisabledIds()
        {
            GetDisabledIdsCalls++;
            return Task.FromResult<List<AccountRModel>?>(store.Accounts.Values.Where(a => a.Status != EAccountStatus.Active).ToList());
        }
        public string GetEmbeddedSchemaSql() => string.Empty;
    }

    private sealed class InMemoryPermAdapter(InMemoryPermStore store) : IAccountPermissionStorageAdapter
    {
        public int GetAllActiveCalls { get; private set; }
        public int DeleteOldVersionCalls { get; private set; }
        public int DeleteOrphanedCalls { get; private set; }
        public List<string> ReconciledCodes { get; } = [];

        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.GetValueOrDefault(accountId) ?? []);

        public Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId)
        {
            DeleteOldVersionCalls++;
            return Task.FromResult(true);
        }

        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountIdAndControllerCodes(string accountId, string[] controllerCodes) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>([]);

        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByCodes(string[]? codes) =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(
                (codes ?? []).Select(c => store.Controllers.GetValueOrDefault(c)).Where(c => c != null).Cast<AccountPermissionControllerRModel>().ToList());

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
        {
            GetAllActiveCalls++;
            return Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.Values.SelectMany(x => x).ToList());
        }

        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetAll() =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(store.Controllers.Values.ToList());

        public Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByHostCode(string hostCode) =>
            Task.FromResult<List<AccountPermissionControllerRModel>?>(
                store.Controllers.Values.Where(c => string.Equals(c.HostCode, hostCode, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private sealed class InMemoryGroupAdapter : IAccountGroupStorageAdapter
    {
        public Task<List<AccountGroupRModel>?> AccountGroupGetByGroupIds(string[] groupIds, int pageSize, int pageIndex) =>
            Task.FromResult<List<AccountGroupRModel>?>([]);
    }

    private sealed class ColdStartTestRedisFactoryWrapper : Common.Infrastructures.DbFactories.NpOn.RedisFactory.IRedisFactoryWrapper
    {
        private readonly ConcurrentDictionary<string, string> _store = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _hashes = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _sets = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, double>> _zsets = new(StringComparer.Ordinal);
        private readonly Lock _lock = new();

        public string? FactoryOptionCode => "cold-redis";
        public EDb GetDbType() => EDb.Redis;

        private static NpOnWrapperResult Ok()
        {
            var r = new NpOnWrapperResult();
            r.SetSuccess();
            return r;
        }

        public Task<INpOnWrapperResult?> GetAsBaseResult(string key) => Task.FromResult<INpOnWrapperResult?>(Get(key).Result);
        public Task<INpOnWrapperResult?> SetAsBaseResult(string key, string value, TimeSpan? expiry = null)
        {
            _store[key] = value;
            return Task.FromResult<INpOnWrapperResult?>(Ok());
        }
        public Task<INpOnWrapperResult?> DeleteAsBaseResult(string key)
        {
            _store.TryRemove(key, out _);
            return Task.FromResult<INpOnWrapperResult?>(Ok());
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> Get(string key)
        {
            StackExchange.Redis.RedisValue val = _store.TryGetValue(key, out string? v) ? (StackExchange.Redis.RedisValue)v : StackExchange.Redis.RedisValue.Null;
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new(val)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> Set(string key, string value, TimeSpan? expiry = null)
        {
            _store[key] = value;
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)value)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> Delete(string key) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)"1")));
        public Task<INpOnWrapperResult?> GetManyAsBaseResult(params string[] keys) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> SetManyAsBaseResult(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> DeleteManyAsBaseResult(params string[] keys) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> GetMany(params string[] keys) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(null);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SetMany(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(null);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> DeleteMany(params string[] keys) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(null);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> CustomizeString(string commandText) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(null);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> CustomizeCommand(INpOnDbCommand command) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(null);
        public Task<INpOnWrapperResult?> CustomizeStringAsBaseResult(string commandText) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> CustomizeCommandAsBaseResult(INpOnDbCommand command) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Publish(string channel) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Subscribe(Common.Extensions.NpOn.BaseDbFactory.Broadcasts.BaseBroadcastMessage message) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SetIfNotExistsAsync(string key, string value, TimeSpan? expiry = null)
        {
            bool added = _store.TryAdd(key, value);
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)added)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> StringIncrementAsync(string key, long value = 1, TimeSpan? expiry = null)
        {
            long next;
            lock (_lock)
            {
                long cur = _store.TryGetValue(key, out string? s) && long.TryParse(s, out long p) ? p : 0L;
                next = cur + value;
                _store[key] = next.ToString();
            }
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)next)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> HashGetAsync(string key, string field)
        {
            StackExchange.Redis.RedisValue val = _hashes.TryGetValue(key, out var h) && h.TryGetValue(field, out string? v)
                ? (StackExchange.Redis.RedisValue)v
                : StackExchange.Redis.RedisValue.Null;
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new(val)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> HashSetEntryAsync(string key, string field, string value, TimeSpan? expiry = null)
        {
            var h = _hashes.GetOrAdd(key, static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
            h[field] = value;
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)true)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> HashSetAsync(string key, StackExchange.Redis.HashEntry[] entries, TimeSpan? expiry = null)
        {
            var h = _hashes.GetOrAdd(key, static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
            foreach (var e in entries) h[e.Name.ToString()] = e.Value.ToString();
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)true)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisHashWrapper?> HashGetAllAsync(string key)
        {
            StackExchange.Redis.HashEntry[] entries = _hashes.TryGetValue(key, out var h)
                ? h.Select(kvp => new StackExchange.Redis.HashEntry(kvp.Key, kvp.Value)).ToArray()
                : [];
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisHashWrapper?>(new(entries));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> HashDeleteAsync(string key, string field) => HashDeleteAsync(key, [field]);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> HashDeleteAsync(string key, params string[] fields)
        {
            long removed = 0;
            if (_hashes.TryGetValue(key, out var h))
                foreach (var f in fields) if (h.TryRemove(f, out _)) removed++;
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)removed)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SetAddAsync(string key, string member, TimeSpan? expiry = null) => SetAddAsync(key, [member], expiry);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SetAddAsync(string key, string[] members, TimeSpan? expiry = null)
        {
            var s = _sets.GetOrAdd(key, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
            long added = 0;
            foreach (var m in members) if (s.TryAdd(m, 1)) added++;
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)added)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SetRemoveAsync(string key, string member) => SetRemoveAsync(key, [member]);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SetRemoveAsync(string key, string[] members) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)0L)));
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SetMembersAsync(string key)
        {
            StackExchange.Redis.RedisValue[] vals = _sets.TryGetValue(key, out var s)
                ? s.Keys.Select(static k => (StackExchange.Redis.RedisValue)k).ToArray()
                : [];
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new(vals)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SortedSetAddAsync(string key, string member, double score, TimeSpan? expiry = null)
        {
            var z = _zsets.GetOrAdd(key, static _ => new ConcurrentDictionary<string, double>(StringComparer.Ordinal));
            z[member] = score;
            return Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)1L)));
        }
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SortedSetRemoveAsync(string key, string member) => SortedSetRemoveAsync(key, [member]);
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SortedSetRemoveAsync(string key, string[] members) => Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)0L)));
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SortedSetRangeByScoreAsync(string key, double minScore = double.NegativeInfinity, double maxScore = double.PositiveInfinity, StackExchange.Redis.Exclude exclude = StackExchange.Redis.Exclude.None, StackExchange.Redis.Order order = StackExchange.Redis.Order.Ascending, long skip = 0, long take = -1) =>
            Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new(Array.Empty<StackExchange.Redis.RedisValue>())));
        public Task<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(string key, double minScore = double.NegativeInfinity, double maxScore = double.PositiveInfinity, StackExchange.Redis.Exclude exclude = StackExchange.Redis.Exclude.None) =>
            Task.FromResult<Common.Infrastructures.NpOn.RedisExtCm.Results.RedisValueWrapper?>(new(new((StackExchange.Redis.RedisValue)0L)));

        public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Task.FromResult(new List<T>());
        public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Task.FromResult(new List<T>());
        public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) => Task.FromResult<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?>(new());
        public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain => new NpOnDbCommand(EDb.Redis, "-- cold");
        public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
    }
}
