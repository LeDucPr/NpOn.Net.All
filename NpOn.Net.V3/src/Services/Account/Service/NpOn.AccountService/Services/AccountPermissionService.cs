using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.Extensions.Logging;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore.Services;
using NpOn.Security.Jwt.Attributes;
using Common.Extensions.NpOn.Saga.Ports;
using Common.Extensions.NpOn.Saga.Runtime;
using NpOn.Data.Postgres;
using AccountDomain = MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains.Account;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

/// <summary>
/// Permission catalog, base permission, and per-account exception management gRPC service.
/// Uses bounded striped in-process locks (<see cref="KeyedStripedLockPool"/>) combined with
/// PostgreSQL Saga transactional advisory locks (<c>pg_advisory_xact_lock</c>) and strict
/// post-commit Redis cache/version updates.
/// </summary>
public sealed partial class AccountPermissionService(
    IAuthenticationStorageAdapter authenticationStorageAdapter,
    IAccountPermissionStorageAdapter accountPermissionStorageAdapter,
    IAccountTokenAndPermissionRedisRepository redisRepository,
    IAccountGroupStorageAdapter accountGroupStorageAdapter,
    IPostgresFactoryWrapper baseRepository,
    ILogger<AccountPermissionService> logger,
    ISagaRuntimeAccessor? sagaRuntimeAccessor = null
) : CommonService(logger), IAccountPermissionInternalService
{
    private static readonly KeyedStripedLockPool HostCatalogLockPool = new();
    private static readonly KeyedStripedLockPool AccountLockPool = new();

    public static bool HasEffectiveBasePermission(
        long accountPermissionMask,
        EPermission controllerPermission,
        EPermission? requiredPermission = null)
    {
        if (accountPermissionMask == 0 || controllerPermission == EPermission.Unknown)
            return false;

        if ((accountPermissionMask & (long)controllerPermission) == 0)
            return false;

        if (requiredPermission.HasValue && requiredPermission.Value != EPermission.Unknown)
            return (accountPermissionMask & (long)requiredPermission.Value) != 0;

        return true;
    }

    public static long ToPermissionMask(AccountRModel? account) =>
        account?.Permission is { } permission ? (long)permission : 0L;

    [PermissionController(AccountPermissionCodes.AccountPermissionRead, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    public async Task<CommonResponse<AccountPermissionExceptionRModel[]?>>
        AccountPermissionExceptionQuickGetByAccountId(
            AccountPermissionExceptionGetByAccountIdQuery exceptionGetByAccountIdQuery)
    {
        return await CommonProcess<AccountPermissionExceptionRModel[]?>(async response =>
        {
            var (_, survivingExceptions, _) = await HealAndBuildPermissionStateAsync(
                exceptionGetByAccountIdQuery.AccountId,
                persistToRedis: true).ConfigureAwait(false);
            response.Data = survivingExceptions.ToArray();
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    public async Task<CommonResponse<AccountPermissionExceptionCacheState?>> HealAndRefreshPermissionState(
        string accountId)
    {
        return await CommonProcess<AccountPermissionExceptionCacheState?>(async response =>
        {
            var (state, _, _) = await HealAndBuildPermissionStateAsync(accountId, persistToRedis: true)
                .ConfigureAwait(false);
            response.Data = state;
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    public async Task<CommonResponse<AccountPermissionControllerRModel?>> GetPermissionControllerByCode(
        string controllerCode)
    {
        return await CommonProcess<AccountPermissionControllerRModel?>(async response =>
        {
            if (string.IsNullOrWhiteSpace(controllerCode))
            {
                response.Data = null;
                response.SetSuccess();
                return;
            }

            List<AccountPermissionControllerRModel>? controllers =
                await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes([controllerCode])
                    .ConfigureAwait(false);
            if (controllers == null)
            {
                response.Data = null;
                response.SetFail("Failed to load permission controller metadata");
                return;
            }

            Dictionary<string, AccountPermissionControllerRModel> map = BuildControllerMap(controllers);
            response.Data = map.GetValueOrDefault(controllerCode);
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    public async Task<CommonResponse<bool>> ChangeAccountBasePermissionAsync(
        Guid accountId,
        EPermission newPermission,
        CancellationToken cancellationToken = default)
    {
        return await CommonProcess<bool>(async response =>
        {
            if (accountId == Guid.Empty)
            {
                response.Data = false;
                response.SetFail("AccountId is required");
                return;
            }

            string accountIdAsString = accountId.AsDefaultString();
            using IDisposable accountLock = await AccountLockPool
                .AcquireAsync(accountIdAsString, cancellationToken)
                .ConfigureAwait(false);

            AccountRModel? account = await authenticationStorageAdapter.AccountGetById(accountIdAsString)
                .ConfigureAwait(false);
            if (account == null)
            {
                response.Data = false;
                response.SetFail("Account not found");
                return;
            }

            long newAccountMask = (long)newPermission;
            List<AccountPermissionExceptionRModel>? existingExceptions =
                await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountIdAsString)
                    .ConfigureAwait(false);

            List<AccountPermissionException> toDelete = [];
            Dictionary<string, bool> survivingMap = new(StringComparer.OrdinalIgnoreCase);

            if (existingExceptions is { Count: > 0 })
            {
                string[] codes = existingExceptions
                    .Select(x => x.ControllerCode)
                    .Where(static c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                List<AccountPermissionControllerRModel>? controllers = codes.Length > 0
                    ? await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(codes)
                        .ConfigureAwait(false)
                    : [];

                if (controllers == null)
                {
                    response.Data = false;
                    response.SetFail("Failed to load permission controller metadata");
                    return;
                }

                Dictionary<string, AccountPermissionControllerRModel> controllerMap = BuildControllerMap(controllers);
                AccountPermissionException[] existingDomains = existingExceptions.Select(ToDomain).ToArray();
                (List<AccountPermissionException> surviving, List<AccountPermissionException> redundant) =
                    PartitionExceptionChanges(newAccountMask, existingDomains, controllerMap);
                toDelete.AddRange(redundant);
                survivingMap = surviving.ToDictionary(
                    x => x.ControllerCode,
                    x => x.AccessPermission == EPermissionAccessController.Enable,
                    StringComparer.OrdinalIgnoreCase);
            }

            var updatedAccount = new AccountDomain(account)
            {
                Permission = newPermission,
                UpdatedAt = DateTime.UtcNow
            };

            // Read-only version computation before PG commit; Redis is mutated strictly AFTER CommitAsync succeeds.
            long catalogVersion = await redisRepository.GetPermissionCatalogVersion().ConfigureAwait(false);
            long currentAccountVersion = await redisRepository.GetAccountPermissionVersionAsync(accountIdAsString)
                .ConfigureAwait(false);
            long nextAccountVersion = ComputeNextAccountPermissionVersion(catalogVersion, currentAccountVersion);

            var updatedEvent = new PermissionUpdatedEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = accountId,
                PermissionVersion = nextAccountVersion,
                CatalogVersion = catalogVersion,
                PermissionOverrides = survivingMap,
                IsCatalogBump = false,
                IsFullAccountOverrideMap = true,
                OccurredUtc = DateTime.UtcNow
            };

            var saga = baseRepository
                .WithSaga(accountId, sagaRuntimeAccessor)
                .WithLock($"acc_perm_exc:{accountIdAsString}")
                .Update([updatedAccount]);

            if (toDelete.Count > 0)
            {
                saga.Delete(toDelete);
            }

            var commit = await saga
                .PublishOutboxEvent(
                    nameof(PermissionUpdatedEvent),
                    accountIdAsString,
                    updatedEvent,
                    preVersion: 0,
                    postVersion: 1)
                .CommitAsync(response, "Change account base permission fail", cancellationToken)
                .ConfigureAwait(false);

            if (!commit.Succeeded)
            {
                response.Data = false;
                return;
            }

            await redisRepository
                .AdvanceAccountPermissionVersionAsync(accountIdAsString, nextAccountVersion, cancellationToken)
                .ConfigureAwait(false);

            await HealAndBuildPermissionStateAsync(
                accountIdAsString,
                persistToRedis: true,
                accountPermissionVersionOverride: nextAccountVersion).ConfigureAwait(false);

            response.Data = true;
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Deduplicates controller rows that share the same host-agnostic logical <c>Code</c>
    /// across multiple hosts (e.g., <c>NpOn.SSO</c> and <c>NpOn.AccountService</c>),
    /// applying fail-closed intersection if host masks ever diverge.
    /// </summary>
    internal static Dictionary<string, AccountPermissionControllerRModel> BuildControllerMap(
        IEnumerable<AccountPermissionControllerRModel> controllers)
    {
        var map = new Dictionary<string, AccountPermissionControllerRModel>(StringComparer.OrdinalIgnoreCase);
        foreach (AccountPermissionControllerRModel ctrl in controllers)
        {
            if (string.IsNullOrWhiteSpace(ctrl.Code))
                continue;

            if (!map.TryGetValue(ctrl.Code, out AccountPermissionControllerRModel? existing))
            {
                map[ctrl.Code] = ctrl;
                continue;
            }

            EPermission effectivePermission = existing.Permission & ctrl.Permission;
            EPermission? effectiveRequired = (existing.RequiredPermission, ctrl.RequiredPermission) switch
            {
                (null, var r) => r,
                (var l, null) => l,
                (var l, var r) => l.Value | r.Value
            };

            map[ctrl.Code] = existing with
            {
                Permission = effectivePermission,
                RequiredPermission = effectiveRequired
            };
        }

        return map;
    }

    private static long ComputeNextAccountPermissionVersion(long catalogVersion, long currentAccountVersion) =>
        Math.Max(Math.Max(catalogVersion, currentAccountVersion) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static AccountPermissionException ToDomain(AccountPermissionExceptionRModel model) => new()
    {
        AccountId = model.AccountId,
        ControllerCode = model.ControllerCode,
        AccessPermission = model.AccessPermission,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };
}
