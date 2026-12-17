using System.Collections.Concurrent;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.Extensions.Logging;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore.Services;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Services;
using AccountDomain = MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains.Account;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

public sealed class AccountPermissionService(
    IAuthenticationStorageAdapter authenticationStorageAdapter,
    IAccountPermissionStorageAdapter accountPermissionStorageAdapter,
    IAccountTokenAndPermissionRedisRepository redisRepository,
    IAccountGroupStorageAdapter accountGroupStorageAdapter,
    IPostgresFactoryWrapper baseRepository,
    ILogger<AccountPermissionService> logger,
    ISagaRuntimeAccessor? sagaRuntimeAccessor = null
) : CommonService(logger), IAccountPermissionInternalService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> HostCatalogSyncLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> AccountPermissionLocks =
        new(StringComparer.OrdinalIgnoreCase);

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

    [PermissionController(EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    public async Task<CommonResponse<AccountPermissionExceptionRModel[]?>>
        AccountPermissionExceptionQuickGetByAccountId(
            AccountPermissionExceptionGetByAccountIdQuery exceptionGetByAccountIdQuery)
    {
        return await CommonProcess<AccountPermissionExceptionRModel[]?>(async response =>
        {
            var (_, survivingExceptions, _) = await HealAndBuildPermissionStateAsync(
                exceptionGetByAccountIdQuery.AccountId,
                persistToRedis: true);
            response.Data = survivingExceptions.ToArray();
            response.SetSuccess();
        });
    }

    public async Task<CommonResponse<AccountPermissionExceptionCacheState?>> HealAndRefreshPermissionState(
        string accountId)
    {
        return await CommonProcess<AccountPermissionExceptionCacheState?>(async response =>
        {
            var (state, _, _) = await HealAndBuildPermissionStateAsync(accountId, persistToRedis: true);
            response.Data = state;
            response.SetSuccess();
        });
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

            var controllers = await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes([controllerCode]);
            if (controllers == null)
            {
                response.Data = null;
                response.SetFail("Failed to load permission controller metadata");
                return;
            }

            response.Data = controllers.FirstOrDefault(x =>
                string.Equals(x.Code, controllerCode, StringComparison.OrdinalIgnoreCase));
            response.SetSuccess();
        });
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
            using var accountLock = await AcquireAccountLocksAsync([accountIdAsString], cancellationToken)
                .ConfigureAwait(false);

            AccountRModel? account = await authenticationStorageAdapter.AccountGetById(accountIdAsString);
            if (account == null)
            {
                response.Data = false;
                response.SetFail("Account not found");
                return;
            }

            long newAccountMask = (long)newPermission;
            List<AccountPermissionExceptionRModel>? existingExceptions =
                await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountIdAsString);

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
                    : [];

                if (controllers == null)
                {
                    response.Data = false;
                    response.SetFail("Failed to load permission controller metadata");
                    return;
                }

                var controllerMap = controllers.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
                var existingDomains = existingExceptions.Select(ToDomain).ToArray();
                var (surviving, redundant) = PartitionExceptionChanges(newAccountMask, existingDomains, controllerMap);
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

            long catalogVersion = await redisRepository.GetPermissionCatalogVersion();
            long nextAccountVersion = await redisRepository.BumpAccountPermissionVersionAsync(accountIdAsString);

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
                .CommitAsync(response, "Change account base permission fail", cancellationToken);

            if (!commit.Succeeded)
            {
                response.Data = false;
                return;
            }

            await HealAndBuildPermissionStateAsync(
                accountIdAsString,
                persistToRedis: true,
                accountPermissionVersionOverride: nextAccountVersion);

            response.Data = true;
            response.SetSuccess();
        });
    }

    [InterServiceOnly]
    public async Task<CommonResponse<bool>> SyncPermissionWithController(
        AccountPermissionControllerAddOrChangeCommand[] command)
    {
        return await CommonProcess<bool>(async response =>
        {
            if (command.Length == 0)
            {
                response.Data = true;
                response.SetSuccess();
                return;
            }

            var hostGroups = command
                .Where(static x => !string.IsNullOrWhiteSpace(x.HostCode) && !string.IsNullOrWhiteSpace(x.ControllerName))
                .GroupBy(static x => x.HostCode.Trim(), StringComparer.OrdinalIgnoreCase)
                .OrderBy(static g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (IGrouping<string, AccountPermissionControllerAddOrChangeCommand> group in hostGroups)
            {
                string hostCode = group.Key;
                SemaphoreSlim hostLock = HostCatalogSyncLocks.GetOrAdd(hostCode, static _ => new SemaphoreSlim(1, 1));
                await hostLock.WaitAsync().ConfigureAwait(false);
                IDisposable? distributedLock = null;
                try
                {
                    distributedLock = await redisRepository
                        .TryAcquireDistributedLockAsync(
                            $"perm_catalog_lock:{hostCode}",
                            TimeSpan.FromSeconds(15),
                            TimeSpan.FromSeconds(10))
                        .ConfigureAwait(false);
                    if (distributedLock is null)
                    {
                        response.Data = false;
                        response.SetFail($"Timeout acquiring permission catalog lock for host '{hostCode}'.");
                        return;
                    }

                    AccountPermissionControllerAddOrChangeCommand[] sortedCommands = group
                        .GroupBy(static c => c.Code, StringComparer.OrdinalIgnoreCase)
                        .Select(static g => g.Last())
                        .OrderBy(static c => c.Code, StringComparer.Ordinal)
                        .ToArray();

                    if (sortedCommands.Length == 0)
                        continue;

                    Guid computedVersionId = ResolveBatchVersionId(hostCode, sortedCommands);

                    List<AccountPermissionControllerRModel>? existingRows =
                        await accountPermissionStorageAdapter.AccountPermissionControllerGetByHostCode(hostCode);

                    if (existingRows != null &&
                        existingRows.Count == sortedCommands.Length &&
                        existingRows.All(r => r.VersionId == computedVersionId))
                    {
                        continue;
                    }

                    var existingByCode = (existingRows ?? [])
                        .ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);

                    var bitmaskChangedCodes = new List<string>();
                    var domainsToUpsert = new List<AccountPermissionController>(sortedCommands.Length);

                    foreach (AccountPermissionControllerAddOrChangeCommand cmd in sortedCommands)
                    {
                        AccountPermissionControllerAddOrChangeCommand stampedCmd =
                            cmd.VersionId == computedVersionId ? cmd : cmd with { VersionId = computedVersionId };
                        domainsToUpsert.Add(new AccountPermissionController(stampedCmd));

                        if (existingByCode.TryGetValue(cmd.Code, out AccountPermissionControllerRModel? prev))
                        {
                            EPermission prevReq = prev.RequiredPermission ?? EPermission.Unknown;
                            EPermission nextReq = cmd.RequiredPermission ?? EPermission.Unknown;
                            if (prev.Permission != cmd.Permission || prevReq != nextReq)
                            {
                                bitmaskChangedCodes.Add(cmd.Code);
                            }
                        }
                    }

                    var saga = baseRepository
                        .WithSaga(IndexerMode.CreateGuidV7(), sagaRuntimeAccessor)
                        .WithLock($"perm_catalog:{hostCode}")
                        .Merge(domainsToUpsert);

                    if (bitmaskChangedCodes.Count > 0)
                    {
                        long nextCatalogVersion = await redisRepository.BumpPermissionCatalogVersion();
                        var permissionUpdated = new PermissionUpdatedEvent
                        {
                            EventId = IndexerMode.CreateGuidV7(),
                            AccountId = null,
                            PermissionVersion = nextCatalogVersion,
                            CatalogVersion = nextCatalogVersion,
                            IsCatalogBump = true,
                            OccurredUtc = DateTime.UtcNow
                        };

                        saga.PublishOutboxEvent(
                            nameof(PermissionUpdatedEvent),
                            "catalog",
                            permissionUpdated,
                            preVersion: 0,
                            postVersion: 1);
                    }

                    var commit = await saga.CommitAsync(response, "Sync AccountPermissionControllers fail");
                    if (!commit.Succeeded)
                    {
                        response.Data = false;
                        return;
                    }

                    if (bitmaskChangedCodes.Count > 0)
                    {
                        await accountPermissionStorageAdapter.AccountPermissionExceptionsReconcileByControllerCodes(
                            bitmaskChangedCodes.ToArray());

                        IReadOnlyList<string> overrideAccountIds = await redisRepository.GetOverrideAccountIdsAsync();
                        foreach (string accId in overrideAccountIds)
                        {
                            await HealAndBuildPermissionStateAsync(accId, persistToRedis: true);
                        }
                    }
                }
                finally
                {
                    distributedLock?.Dispose();
                    hostLock.Release();
                }
            }

            response.Data = true;
            response.SetSuccess();
        });
    }

    [InterServiceOnly]
    public async Task<CommonResponse<bool>> ClearOldControllersVersion(
        AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand command)
    {
        return await CommonProcess<bool>(async response =>
        {
            if (!await accountPermissionStorageAdapter.AccountPermissionExceptionDeleteOldVersionByHostCode(
                    command.HostCode, command.VersionId.AsDefaultString()))
            {
                response.Data = false;
                response.SetFail("ClearOldControllersVersion fail");
                return;
            }

            await accountPermissionStorageAdapter.AccountPermissionExceptionDeleteOrphaned();
            long nextCatalogVersion = await redisRepository.BumpPermissionCatalogVersion();

            var catalogBumpEvent = new PermissionUpdatedEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = null,
                PermissionVersion = nextCatalogVersion,
                CatalogVersion = nextCatalogVersion,
                IsCatalogBump = true,
                OccurredUtc = DateTime.UtcNow
            };

            await baseRepository
                .WithSaga(IndexerMode.CreateGuidV7(), sagaRuntimeAccessor)
                .PublishOutboxEvent(
                    nameof(PermissionUpdatedEvent),
                    "catalog",
                    catalogBumpEvent,
                    preVersion: 0,
                    postVersion: 1)
                .CommitAsync(response, "ClearOldControllersVersion outbox fail");

            response.Data = true;
            response.SetSuccess();
        });
    }

    [PermissionController(EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    public async Task<CommonResponse<bool>> AddOrChangeAccountPermissionException(
        AccountPermissionExceptionAddOrChangeCommand[] commands)
    {
        return await CommonProcess<bool>(async response =>
        {
            if (commands.Length == 0)
            {
                response.Data = true;
                response.SetSuccess();
                return;
            }

            if (commands.Select(x => x.AccountId).Distinct().ToArray() is { Length: > 1 })
            {
                response.SetFail("To many AccountId in Commands");
                return;
            }

            if (commands.Select(x => x.ControllerCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray().Length != commands.Length)
            {
                response.SetFail("ControllerCode Duplicated in Commands");
                return;
            }

            Guid accountId = commands.First().AccountId;
            string accountIdAsString = accountId.AsDefaultString();
            AccountPermissionException[] incomingExceptions =
                commands.Select(AccountPermissionException.FromCommands).ToArray();

            using var accountLock = await AcquireAccountLocksAsync([accountIdAsString], CancellationToken.None)
                .ConfigureAwait(false);

            AccountRModel? accountTakePermission = await authenticationStorageAdapter.AccountGetById(accountIdAsString);
            if (accountTakePermission == null)
            {
                response.SetFail("Account not found");
                return;
            }

            long accountMask = ToPermissionMask(accountTakePermission);

            string[] requestedCodes = incomingExceptions
                .Select(x => x.ControllerCode)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            List<AccountPermissionControllerRModel>? rAccountPermissions =
                await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(requestedCodes);

            if (rAccountPermissions is not { Count: > 0 } ||
                rAccountPermissions.Count != requestedCodes.Length)
            {
                response.SetFail("ControllerCode not found");
                return;
            }

            var controllerMap = rAccountPermissions.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);

            List<AccountPermissionExceptionRModel>? existingExceptions =
                await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountIdAsString);
            if (existingExceptions is { Count: > 0 })
            {
                string[] missingExistingCodes = existingExceptions
                    .Select(x => x.ControllerCode)
                    .Where(c => !string.IsNullOrWhiteSpace(c) && !controllerMap.ContainsKey(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (missingExistingCodes.Length > 0)
                {
                    List<AccountPermissionControllerRModel>? extraControllers =
                        await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(missingExistingCodes);
                    if (extraControllers != null)
                    {
                        foreach (AccountPermissionControllerRModel ctrl in extraControllers)
                        {
                            controllerMap[ctrl.Code] = ctrl;
                        }
                    }
                }
            }

            var mergedByCode = new Dictionary<string, AccountPermissionException>(StringComparer.OrdinalIgnoreCase);
            if (existingExceptions is { Count: > 0 })
            {
                foreach (AccountPermissionExceptionRModel existing in existingExceptions)
                {
                    if (!string.IsNullOrWhiteSpace(existing.ControllerCode))
                    {
                        mergedByCode[existing.ControllerCode] = ToDomain(existing);
                    }
                }
            }

            foreach (AccountPermissionException incoming in incomingExceptions)
            {
                mergedByCode[incoming.ControllerCode] = incoming;
            }

            var (permissionExceptionsNeedChange, incomingNeedDelete) =
                PartitionExceptionChanges(accountMask, incomingExceptions, controllerMap);
            var (survivingMerged, redundantExisting) =
                PartitionExceptionChanges(accountMask, mergedByCode.Values, controllerMap);

            var deleteByCode = new Dictionary<string, AccountPermissionException>(StringComparer.OrdinalIgnoreCase);
            foreach (AccountPermissionException del in incomingNeedDelete)
                deleteByCode[del.ControllerCode] = del;
            foreach (AccountPermissionException del in redundantExisting)
                deleteByCode.TryAdd(del.ControllerCode, del);

            var survivingMap = survivingMerged.ToDictionary(
                s => s.ControllerCode,
                s => s.AccessPermission == EPermissionAccessController.Enable,
                StringComparer.OrdinalIgnoreCase);

            long catalogVersion = await redisRepository.GetPermissionCatalogVersion();
            long nextAccountVersion = await redisRepository.BumpAccountPermissionVersionAsync(accountIdAsString);

            var saga = baseRepository
                .WithSaga(accountId, sagaRuntimeAccessor)
                .WithLock($"acc_perm_exc:{accountIdAsString}");
            if (permissionExceptionsNeedChange.Count > 0)
            {
                saga.Merge(permissionExceptionsNeedChange);
            }

            if (deleteByCode.Count > 0)
            {
                saga.Delete(deleteByCode.Values.ToList());
            }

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

            var commit = await saga
                .PublishOutboxEvent(
                    nameof(PermissionUpdatedEvent),
                    accountIdAsString,
                    updatedEvent,
                    preVersion: 0,
                    postVersion: 1)
                .CommitAsync(response, "Add/Change AccountPermissionExceptions fail");

            if (!commit.Succeeded)
            {
                response.Data = false;
                return;
            }

            await HealAndBuildPermissionStateAsync(
                accountIdAsString,
                persistToRedis: true,
                accountPermissionVersionOverride: nextAccountVersion);

            response.Data = true;
            response.SetSuccess();
        });
    }

    [PermissionController(EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired]
    public async Task<CommonResponse<bool>> AddOrChangeManyAccountPermissionException(
        AccountPermissionExceptionAddOrChangeManyCommand command)
    {
        return await CommonProcess<bool>(async response =>
        {
            if (command.AccountIds is not { Length: > 0 } && command.GroupIds is not { Length: > 0 })
            {
                response.SetFail("AccountIds and GroupIds not null");
                return;
            }

            if (command.ControllerComponents is not { Length: > 0 })
            {
                response.SetFail("ControllerComponents not null");
                return;
            }

            if (command.ControllerComponents
                .Select(x => x.ControllerCode)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() != command.ControllerComponents.Length)
            {
                response.SetFail("ControllerCode Duplicated in Commands");
                return;
            }

            string[]? controllerCodes = command.ControllerComponents
                .Select(x => x.ControllerCode)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            List<AccountPermissionControllerRModel>? rAccountPermissions =
                await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(controllerCodes);

            if (rAccountPermissions is not { Count: > 0 } ||
                rAccountPermissions.Count != controllerCodes?.Length)
            {
                response.SetFail("ControllerCode not found");
                return;
            }

            if (command.AccountIds is { Length: > 0 })
            {
                Guid[] directAccountIds = command.AccountIds
                    .Distinct()
                    .OrderBy(static id => id.ToString("D"), StringComparer.Ordinal)
                    .ToArray();
                if (!await ApplyBatchPermissionExceptionsAsync(directAccountIds, command.ControllerComponents!, rAccountPermissions))
                {
                    response.SetFail("Add/Change AccountPermissionExceptions fail");
                    return;
                }
            }

            string[]? groupIdAsStrings = command.GroupIds?.Select(x => x.AsDefaultString()).ToArray();
            if (groupIdAsStrings is { Length: > 0 })
            {
                const int batchSize = 200;
                int pageIndex = 0;
                while (true)
                {
                    var accountGroups =
                        await accountGroupStorageAdapter.AccountGroupGetByGroupIds(
                            groupIdAsStrings, batchSize, pageIndex);
                    if (accountGroups is not { Count: > 0 })
                        break;

                    Guid[] groupMemberIds = accountGroups
                        .Where(x => x.Member != Guid.Empty)
                        .Select(x => x.Member.AsDefaultGuid())
                        .Distinct()
                        .OrderBy(static id => id.ToString("D"), StringComparer.Ordinal)
                        .ToArray();

                    if (groupMemberIds.Length > 0 &&
                        !await ApplyBatchPermissionExceptionsAsync(groupMemberIds, command.ControllerComponents!, rAccountPermissions))
                    {
                        response.SetFail("Add/Change AccountPermissionExceptions for group fail");
                        return;
                    }

                    pageIndex++;
                }
            }

            response.Data = true;
            response.SetSuccess();
        });
    }

    private async Task<bool> ApplyBatchPermissionExceptionsAsync(
        Guid[] accountIds,
        AccountPermissionExceptionAddOrChangeManyControllerCodeCommand[] controllerComponents,
        List<AccountPermissionControllerRModel> rAccountPermissions)
    {
        Guid[] sortedAccountIds = accountIds
            .Where(static id => id != Guid.Empty)
            .Distinct()
            .OrderBy(static id => id.ToString("D"), StringComparer.Ordinal)
            .ToArray();

        var permissionExceptions = sortedAccountIds
            .SelectMany(accountId => controllerComponents.Select(controllerComponent =>
                new AccountPermissionException
                {
                    AccountId = accountId,
                    ControllerCode = controllerComponent.ControllerCode,
                    AccessPermission = controllerComponent.AccessPermission,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                }))
            .ToArray();

        return await ChangePermissionAccount(sortedAccountIds, permissionExceptions, rAccountPermissions);
    }

    private async Task<bool> ChangePermissionAccount(
        Guid[]? accountIds,
        AccountPermissionException[] permissionExceptions,
        List<AccountPermissionControllerRModel> rAccountPermissions)
    {
        if (accountIds is not { Length: > 0 })
            return true;

        Guid[] sortedIds = accountIds
            .Where(static id => id != Guid.Empty)
            .Distinct()
            .OrderBy(static id => id.ToString("D"), StringComparer.Ordinal)
            .ToArray();

        if (sortedIds.Length == 0)
            return true;

        string[] sortedIdStrings = sortedIds.Select(static id => id.ToString("D")).ToArray();
        using var accountLocks = await AcquireAccountLocksAsync(sortedIdStrings, CancellationToken.None)
            .ConfigureAwait(false);

        List<AccountRModel>? accountsTakePermission =
            await authenticationStorageAdapter.AccountGetByIds(sortedIdStrings);
        if (accountsTakePermission is not { Count: > 0 })
            return true;

        List<AccountRModel> orderedAccounts = accountsTakePermission
            .OrderBy(static a => a.Id.ToString("D"), StringComparer.Ordinal)
            .ToList();

        var baseControllerMap = rAccountPermissions.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        long catalogVersion = await redisRepository.GetPermissionCatalogVersion();

        foreach (AccountRModel accountTakePermission in orderedAccounts)
        {
            string accountIdStr = accountTakePermission.Id.AsDefaultString();
            long accountMask = ToPermissionMask(accountTakePermission);
            var accountScopedExceptions = permissionExceptions
                .Where(x => x.AccountId == accountTakePermission.Id)
                .ToArray();

            var effectiveControllerMap = new Dictionary<string, AccountPermissionControllerRModel>(
                baseControllerMap,
                StringComparer.OrdinalIgnoreCase);

            List<AccountPermissionExceptionRModel>? existingExceptions =
                await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountIdStr);

            if (existingExceptions is { Count: > 0 })
            {
                string[] missingCodes = existingExceptions
                    .Select(x => x.ControllerCode)
                    .Where(c => !string.IsNullOrWhiteSpace(c) && !effectiveControllerMap.ContainsKey(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (missingCodes.Length > 0)
                {
                    List<AccountPermissionControllerRModel>? extra =
                        await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(missingCodes);
                    if (extra != null)
                    {
                        foreach (AccountPermissionControllerRModel ctrl in extra)
                        {
                            effectiveControllerMap[ctrl.Code] = ctrl;
                        }
                    }
                }
            }

            var mergedByCode = new Dictionary<string, AccountPermissionException>(StringComparer.OrdinalIgnoreCase);
            if (existingExceptions is { Count: > 0 })
            {
                foreach (AccountPermissionExceptionRModel existing in existingExceptions)
                {
                    if (!string.IsNullOrWhiteSpace(existing.ControllerCode))
                    {
                        mergedByCode[existing.ControllerCode] = ToDomain(existing);
                    }
                }
            }

            foreach (AccountPermissionException incoming in accountScopedExceptions)
            {
                mergedByCode[incoming.ControllerCode] = incoming;
            }

            var (changes, incomingDeletes) =
                PartitionExceptionChanges(accountMask, accountScopedExceptions, effectiveControllerMap);
            var (survivingMerged, redundantExisting) =
                PartitionExceptionChanges(accountMask, mergedByCode.Values, effectiveControllerMap);

            var deleteByCode = new Dictionary<string, AccountPermissionException>(StringComparer.OrdinalIgnoreCase);
            foreach (AccountPermissionException del in incomingDeletes)
                deleteByCode[del.ControllerCode] = del;
            foreach (AccountPermissionException del in redundantExisting)
                deleteByCode.TryAdd(del.ControllerCode, del);

            var survivingMap = survivingMerged.ToDictionary(
                s => s.ControllerCode,
                s => s.AccessPermission == EPermissionAccessController.Enable,
                StringComparer.OrdinalIgnoreCase);

            long nextAccountVersion = await redisRepository.BumpAccountPermissionVersionAsync(accountIdStr);

            var updatedEvent = new PermissionUpdatedEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = accountTakePermission.Id,
                PermissionVersion = nextAccountVersion,
                CatalogVersion = catalogVersion,
                PermissionOverrides = survivingMap,
                IsCatalogBump = false,
                IsFullAccountOverrideMap = true,
                OccurredUtc = DateTime.UtcNow
            };

            var saga = baseRepository
                .WithSaga(accountTakePermission.Id, sagaRuntimeAccessor)
                .WithLock($"acc_perm_exc:{accountIdStr}");

            if (changes.Count > 0)
                saga.Merge(changes);
            if (deleteByCode.Count > 0)
                saga.Delete(deleteByCode.Values.ToList());

            var outboxResponse = new CommonResponse();
            var commit = await saga
                .PublishOutboxEvent(nameof(PermissionUpdatedEvent), accountIdStr, updatedEvent, preVersion: 0, postVersion: 1)
                .CommitAsync(outboxResponse, "Publish permission update outbox fail");

            if (!commit.Succeeded)
                return false;

            await HealAndBuildPermissionStateAsync(
                accountIdStr,
                persistToRedis: true,
                accountPermissionVersionOverride: nextAccountVersion);
        }

        return true;
    }

    private static Guid ResolveBatchVersionId(
        string hostCode,
        AccountPermissionControllerAddOrChangeCommand[] sortedCommands)
    {
        Guid first = sortedCommands[0].VersionId;
        if (first != Guid.Empty && sortedCommands.All(c => c.VersionId == first))
            return first;

        PermissionCatalogEntry[] entries = sortedCommands
            .Select(c => new PermissionCatalogEntry
            {
                HostCode = hostCode,
                Code = c.Code,
                Permission = (long)c.Permission,
                RequiredPermission = c.RequiredPermission.HasValue ? (long)c.RequiredPermission.Value : 0L,
                Description = c.Description
            })
            .ToArray();

        return PermissionCatalogSyncService.ComputeDeterministicVersionId(entries);
    }

    private static (List<AccountPermissionException> NeedChange, List<AccountPermissionException> NeedDelete)
        PartitionExceptionChanges(
            long accountMask,
            IEnumerable<AccountPermissionException> exceptions,
            IReadOnlyDictionary<string, AccountPermissionControllerRModel> controllerMap)
    {
        List<AccountPermissionException> needChange = [];
        List<AccountPermissionException> needDelete = [];

        foreach (var ex in exceptions)
        {
            bool hasBaseAccess = controllerMap.TryGetValue(ex.ControllerCode, out var ctrl)
                                 && HasEffectiveBasePermission(accountMask, ctrl.Permission, ctrl.RequiredPermission);

            bool isValidOverride =
                (hasBaseAccess && ex.AccessPermission == EPermissionAccessController.Disable)
                || (!hasBaseAccess && ex.AccessPermission == EPermissionAccessController.Enable);

            if (isValidOverride)
                needChange.Add(ex);
            else
                needDelete.Add(ex);
        }

        return (needChange, needDelete);
    }

    private async Task<(
        AccountPermissionExceptionCacheState? State,
        List<AccountPermissionExceptionRModel> SurvivingExceptions,
        int HealedCount)> HealAndBuildPermissionStateAsync(
            string accountId,
            bool persistToRedis,
            long? accountPermissionVersionOverride = null)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return (null, [], 0);

        long catalogVersion = await redisRepository.GetPermissionCatalogVersion();
        long effectiveAccountVersion = accountPermissionVersionOverride
            ?? await redisRepository.GetAccountPermissionVersionAsync(accountId);
        long resolvedPermissionVersion = Math.Max(catalogVersion, effectiveAccountVersion);

        AccountRModel? account = await authenticationStorageAdapter.AccountGetById(accountId);
        if (account == null)
        {
            return (new AccountPermissionExceptionCacheState
            {
                CatalogVersion = catalogVersion,
                PermissionVersion = resolvedPermissionVersion,
                BasePermissionMask = 0,
                IsAccountActive = false,
                Exceptions = []
            }, [], 0);
        }

        long baseMask = ToPermissionMask(account);
        bool isActive = account.Status == EAccountStatus.Active;
        List<AccountPermissionExceptionRModel>? rawExceptions =
            await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountId);

        List<AccountPermissionExceptionRModel> surviving = [];
        List<AccountPermissionException> obsoleteToDelete = [];

        if (rawExceptions is { Count: > 0 })
        {
            string[] codes = rawExceptions
                .Select(x => x.ControllerCode)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            List<AccountPermissionControllerRModel>? controllers = codes.Length > 0
                ? await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(codes)
                : [];

            if (controllers == null)
            {
                surviving = rawExceptions;
                var degradedState = new AccountPermissionExceptionCacheState
                {
                    CatalogVersion = catalogVersion,
                    PermissionVersion = resolvedPermissionVersion,
                    BasePermissionMask = baseMask,
                    IsAccountActive = isActive,
                    Exceptions = surviving.Select(x => new AccountPermissionExceptionCacheItem
                    {
                        ControllerCode = x.ControllerCode,
                        AccessPermission = x.AccessPermission
                    }).ToList()
                };
                return (degradedState, surviving, 0);
            }

            var controllerMap = controllers.ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
            foreach (var raw in rawExceptions)
            {
                if (!controllerMap.TryGetValue(raw.ControllerCode, out var ctrl))
                {
                    obsoleteToDelete.Add(ToDomain(raw));
                    continue;
                }

                bool hasBaseAccess = HasEffectiveBasePermission(baseMask, ctrl.Permission, ctrl.RequiredPermission);
                bool isStillMeaningful =
                    (hasBaseAccess && raw.AccessPermission == EPermissionAccessController.Disable)
                    || (!hasBaseAccess && raw.AccessPermission == EPermissionAccessController.Enable);

                if (isStillMeaningful)
                    surviving.Add(raw);
                else
                    obsoleteToDelete.Add(ToDomain(raw));
            }

            if (obsoleteToDelete.Count > 0)
            {
                await baseRepository.Delete(obsoleteToDelete);
            }
        }

        var cacheState = new AccountPermissionExceptionCacheState
        {
            CatalogVersion = catalogVersion,
            PermissionVersion = resolvedPermissionVersion,
            BasePermissionMask = baseMask,
            IsAccountActive = isActive,
            Exceptions = surviving.Select(x => new AccountPermissionExceptionCacheItem
            {
                ControllerCode = x.ControllerCode,
                AccessPermission = x.AccessPermission
            }).ToList()
        };

        if (persistToRedis)
            await redisRepository.SetAccountPermissionState(accountId, cacheState);

        return (cacheState, surviving, obsoleteToDelete.Count);
    }

    private static AccountPermissionException ToDomain(AccountPermissionExceptionRModel model) => new()
    {
        AccountId = model.AccountId,
        ControllerCode = model.ControllerCode,
        AccessPermission = model.AccessPermission,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private async Task<IDisposable> AcquireAccountLocksAsync(
        IReadOnlyList<string> accountIds,
        CancellationToken cancellationToken)
    {
        string[] orderedKeys = accountIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var semaphores = new List<SemaphoreSlim>(orderedKeys.Length);
        var distributedLocks = new List<IDisposable>(orderedKeys.Length);

        try
        {
            foreach (string key in orderedKeys)
            {
                SemaphoreSlim sem = AccountPermissionLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
                await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                semaphores.Add(sem);

                IDisposable? distLock = await redisRepository
                    .TryAcquireDistributedLockAsync(
                        $"acc_perm_exc_lock:{key}",
                        TimeSpan.FromSeconds(15),
                        TimeSpan.FromSeconds(10),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (distLock is null)
                {
                    throw new TimeoutException($"Timed out acquiring distributed permission lock for account '{key}'.");
                }

                distributedLocks.Add(distLock);
            }

            return new CompositeLockReleaser(semaphores, distributedLocks);
        }
        catch
        {
            for (int i = distributedLocks.Count - 1; i >= 0; i--)
                distributedLocks[i].Dispose();
            for (int i = semaphores.Count - 1; i >= 0; i--)
                semaphores[i].Release();
            throw;
        }
    }

    private sealed class CompositeLockReleaser(
        List<SemaphoreSlim> semaphores,
        List<IDisposable> distributedLocks) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            for (int i = distributedLocks.Count - 1; i >= 0; i--)
            {
                try { distributedLocks[i].Dispose(); } catch { }
            }

            for (int i = semaphores.Count - 1; i >= 0; i--)
            {
                try { semaphores[i].Release(); } catch { }
            }
        }
    }
}
