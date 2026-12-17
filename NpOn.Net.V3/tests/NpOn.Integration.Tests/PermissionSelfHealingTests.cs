using System.Collections.Concurrent;
using System.Security.Claims;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Integration.Tests;

/// <summary>
/// V3 Integration tests for AccountPermissionService self-healing, group permission inheritance,
/// exception reconciliation, Push Invalidation, and FailClosedEdgePermissionEvaluator (403 enforcement).
/// </summary>
public sealed class PermissionSelfHealingTests
{
    [Fact]
    public async Task T01_PermissionService_HealsMissingGroupOverrides_AndPopulatesRedisSnapshot()
    {
        var store = new InMemoryPermissionStore();
        Guid accountId = IndexerMode.CreateGuidV7();
        Guid groupId = IndexerMode.CreateGuidV7();

        store.Accounts[accountId.ToString("D")] = new AccountRModel
        {
            Id = accountId,
            UserName = "perm_user",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };
        store.Groups[groupId] = new AccountGroupRModel
        {
            GroupId = groupId,
            Member = accountId,
            GroupType = EAccountGroupType.PermissionGroup,
            Leader = accountId
        };
        store.Controllers["Account/GetUserInfo"] = new AccountPermissionControllerRModel
        {
            Code = "Account/GetUserInfo",
            Permission = EPermission.Administrator
        };
        store.Exceptions[accountId.ToString("D")] =
        [
            new AccountPermissionExceptionRModel
            {
                AccountId = accountId,
                ControllerCode = "Account/GetUserInfo",
                AccessPermission = EPermissionAccessController.Enable
            }
        ];

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var svc = CreatePermissionService(store, redisRepo);

        CommonResponse<AccountPermissionExceptionRModel[]?> quickRes =
            await svc.AccountPermissionExceptionQuickGetByAccountId(
                new AccountPermissionExceptionGetByAccountIdQuery { AccountId = accountId.ToString("D") });

        Assert.True(quickRes.Status, quickRes.Message);
        Assert.NotNull(quickRes.Data);
        Assert.Contains(quickRes.Data!, e => e.ControllerCode == "Account/GetUserInfo");

        EdgeAuthSnapshotRModel snapshot = await redisRepo.BuildEdgeAuthSnapshotAsync();
        EdgeAuthPermissionOverrideRModel? ovr = snapshot.PermissionOverrides
            .FirstOrDefault(o => string.Equals(o.AccountId, accountId.ToString("D"), StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(ovr);
        Assert.True(ovr!.Overrides["Account/GetUserInfo"]);
    }

    [Fact]
    public async Task T02_FailClosedEdgePermissionEvaluator_EnforcesBitmask_Overrides_AndCatalogBump()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();
        string accountId = IndexerMode.CreateGuidV7().ToString("D");

        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 5L,
            PermissionOverrides =
            [
                new AccountPermissionSnapshotItem
                {
                    AccountId = accountId,
                    PermissionVersion = 5L,
                    Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["NpOn.SSO/Account/Restricted"] = false,
                        ["NpOn.SSO/Account/Elevated"] = true
                    }
                }
            ]
        });

        // 1. User mask matches controller + required -> allowed (non-overridden endpoint)
        Assert.True(await evaluator.IsAuthorizedAsync(
            accountId,
            basePermissionMask: (long)EPermission.User,
            requiredPermissionMask: (long)EPermission.User,
            controllerCode: "NpOn.SSO/Account/GetInfo",
            tokenPermissionVersion: 5L));

        // 2. Explicit override deny -> blocked (403) even when token mask allows it
        Assert.False(await evaluator.IsAuthorizedAsync(
            accountId,
            basePermissionMask: (long)EPermission.Administrator,
            requiredPermissionMask: 0L,
            controllerCode: "NpOn.SSO/Account/Restricted",
            tokenPermissionVersion: 5L));

        // 3. Explicit override allow -> allowed even without base bitmask
        Assert.True(await evaluator.IsAuthorizedAsync(
            accountId,
            basePermissionMask: (long)EPermission.User,
            requiredPermissionMask: 0L,
            controllerCode: "NpOn.SSO/Account/Elevated",
            tokenPermissionVersion: 5L));

        // 4. Stale token perm_ver after CatalogBumped push invalidation -> stale + denied
        var subscriber = new EdgeAuthInvalidationSubscriber(
            new InMemoryTokenRevocationCache(),
            evaluator);
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.CatalogBumped,
            CatalogVersion = 6L
        });

        Assert.True(await evaluator.IsPermissionVersionStaleAsync(accountId, 5L));
        Assert.False(await evaluator.IsAuthorizedAsync(
            accountId,
            basePermissionMask: (long)EPermission.User,
            requiredPermissionMask: 0L,
            controllerCode: "NpOn.SSO/Account/GetInfo",
            tokenPermissionVersion: 5L));
    }

    [Fact]
    public async Task T02b_PermissionValidationMiddleware_StalePermVer_Returns401WithWwwAuthenticate()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 10L });

        bool nextCalled = false;
        var middleware = new PermissionValidationMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            evaluator);

        string accountId = IndexerMode.CreateGuidV7().ToString("D");
        var ctx = new DefaultHttpContext();
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(SecurityClaimConstants.SubClaim, accountId),
            new Claim(SecurityClaimConstants.PermissionBitmaskClaim, ((long)EPermission.Administrator).ToString()),
            new Claim(SecurityClaimConstants.PermissionVersionClaim, "5")
        ], "Bearer"));

        ctx.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(
                new PermissionControllerAttribute(EPermission.Administrator),
                new PermissionRequiredAttribute("Manage")),
            "ProtectedStalePermVer"));

        var contextSvc = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = ctx },
            new EmptyJwksProvider(),
            Options.Create(new EdgeSecurityOptions()));

        await middleware.InvokeAsync(ctx, contextSvc);
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
        Assert.Equal(
            TokenValidationMiddleware.StalePermissionVersionWwwAuthenticate,
            ctx.Response.Headers["WWW-Authenticate"].ToString());
    }

    [Fact]
    public async Task T03_PermissionValidationMiddleware_MissingRequiredAttributeOrDeny_Returns403Forbidden()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1L });

        bool nextCalled = false;
        var middleware = new PermissionValidationMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            evaluator);

        string accountId = IndexerMode.CreateGuidV7().ToString("D");
        var ctx = new DefaultHttpContext();
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(SecurityClaimConstants.SubClaim, accountId),
            new Claim(SecurityClaimConstants.PermissionBitmaskClaim, ((long)EPermission.User).ToString()),
            new Claim(SecurityClaimConstants.PermissionVersionClaim, "1")
        ], "Bearer"));

        // Endpoint has [PermissionController(Administrator)] WITHOUT [PermissionRequired] -> 403 Forbidden
        ctx.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new PermissionControllerAttribute(EPermission.Administrator)),
            "ProtectedNoRequired"));

        var contextSvc = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = ctx },
            new EmptyJwksProvider(),
            Options.Create(new EdgeSecurityOptions()));

        await middleware.InvokeAsync(ctx, contextSvc);
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Fact]
    public async Task T04_ConcurrentPermissionEvaluation_64Tasks_ThreadSafe()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 10L });

        var tasks = Enumerable.Range(0, 64).Select(async i =>
        {
            string acc = Guid.CreateVersion7().ToString("D");
            bool allowed = await evaluator.IsAuthorizedAsync(
                acc,
                basePermissionMask: (long)(EPermission.User | EPermission.Administrator),
                requiredPermissionMask: (long)EPermission.User,
                controllerCode: $"NpOn.SSO/Ctrl/Action{i % 5}",
                tokenPermissionVersion: 10L);
            Assert.True(allowed);
        });

        await Task.WhenAll(tasks);
    }

    private static AccountPermissionService CreatePermissionService(
        InMemoryPermissionStore store,
        AccountTokenAndPermissionRedisRepository redisRepo)
    {
        var runtimeCtx = new SagaRuntimeContext(
            executor: null,
            auditChannel: null,
            loggerFactory: null,
            fieldPlugins: null,
            coreOptions: new NpOnSagaCoreOptions(),
            telemetryObserver: null,
            postgresMergeStrategy: new StubSagaPostgresMergeStrategy());

        return new AccountPermissionService(
            new InMemoryAuthAdapter(store),
            new InMemoryPermAdapter(store),
            redisRepo,
            new InMemoryGroupAdapter(store),
            new InMemoryPostgresFactoryWrapper(),
            NullLogger<AccountPermissionService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));
    }

    private sealed class InMemoryPermissionStore
    {
        public ConcurrentDictionary<string, AccountRModel> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<Guid, AccountGroupRModel> Groups { get; } = new();
        public ConcurrentDictionary<string, List<AccountPermissionExceptionRModel>> Exceptions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, AccountPermissionControllerRModel> Controllers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class InMemoryAuthAdapter(InMemoryPermissionStore store) : IAuthenticationStorageAdapter
    {
        public Task<List<AccountRModel>?> AccountGetByNumberPhoneOrEmailOrUsername(string p, string e, string u) => Task.FromResult<List<AccountRModel>?>([]);
        public Task<AccountRModel?> AccountGetByUsernameAndPassword(string u, string p) => Task.FromResult<AccountRModel?>(null);
        public Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string rt) => Task.FromResult<List<AccountLoginRModel>?>([]);
        public Task<AccountRModel?> AccountGetById(string accountId) => Task.FromResult(store.Accounts.GetValueOrDefault(accountId));
        public Task<List<AccountRModel>?> AccountGetByIds(string[]? ids) => Task.FromResult<List<AccountRModel>?>([]);
        public Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sid) => Task.FromResult<AccountLoginRModel?>(null);
        public Task<List<AccountRModel>?> AccountGetDisabledIds() =>
            Task.FromResult<List<AccountRModel>?>(store.Accounts.Values.Where(a => a.Status != EAccountStatus.Active).ToList());
        public string GetEmbeddedSchemaSql() => string.Empty;
    }

    private sealed class InMemoryPermAdapter(InMemoryPermissionStore store) : IAccountPermissionStorageAdapter
    {
        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>(store.Exceptions.GetValueOrDefault(accountId) ?? []);

        public Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId) => Task.FromResult(true);

        public Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountIdAndControllerCodes(string accountId, string[] controllerCodes) =>
            Task.FromResult<List<AccountPermissionExceptionRModel>?>(
                (store.Exceptions.GetValueOrDefault(accountId) ?? [])
                .Where(e => controllerCodes.Contains(e.ControllerCode, StringComparer.OrdinalIgnoreCase))
                .ToList());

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

    private sealed class InMemoryGroupAdapter(InMemoryPermissionStore store) : IAccountGroupStorageAdapter
    {
        public Task<List<AccountGroupRModel>?> AccountGroupGetByGroupIds(string[] groupIds, int pageSize, int pageIndex) =>
            Task.FromResult<List<AccountGroupRModel>?>(store.Groups.Values.ToList());
    }
}
