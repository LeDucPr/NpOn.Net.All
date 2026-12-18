using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using NpOn.Grpc.Contracts;
using NpOn.Security.Jwt.Attributes;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

public sealed partial class AccountPermissionService
{
    [PermissionController(AccountPermissionCodes.AccountPermissionManage, EPermission.SystemAdministrator, EPermission.Administrator)]
    [PermissionRequired("Add/Change Permission for user (API)", EPermission.SystemAdministrator, EPermission.Administrator)]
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

            using IDisposable accountLock = await AccountLockPool
                .AcquireAsync(accountIdAsString)
                .ConfigureAwait(false);

            AccountRModel? accountTakePermission =
                await authenticationStorageAdapter.AccountGetById(accountIdAsString).ConfigureAwait(false);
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
                await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(requestedCodes)
                    .ConfigureAwait(false);

            Dictionary<string, AccountPermissionControllerRModel> controllerMap =
                BuildControllerMap(rAccountPermissions ?? []);

            if (controllerMap.Count != requestedCodes.Length ||
                !requestedCodes.All(controllerMap.ContainsKey))
            {
                response.SetFail("ControllerCode not found");
                return;
            }

            List<AccountPermissionExceptionRModel>? existingExceptions =
                await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountIdAsString)
                    .ConfigureAwait(false);

            await PopulateMissingControllersAsync(existingExceptions, controllerMap).ConfigureAwait(false);

            Dictionary<string, AccountPermissionException> mergedByCode =
                MergeExistingAndIncoming(existingExceptions, incomingExceptions);

            (List<AccountPermissionException> permissionExceptionsNeedChange, List<AccountPermissionException> incomingNeedDelete) =
                PartitionExceptionChanges(accountMask, incomingExceptions, controllerMap);
            (List<AccountPermissionException> survivingMerged, List<AccountPermissionException> redundantExisting) =
                PartitionExceptionChanges(accountMask, mergedByCode.Values, controllerMap);

            Dictionary<string, AccountPermissionException> deleteByCode = CombineDeletes(incomingNeedDelete, redundantExisting);

            Dictionary<string, bool> survivingMap = survivingMerged.ToDictionary(
                s => s.ControllerCode,
                s => s.AccessPermission == EPermissionAccessController.Enable,
                StringComparer.OrdinalIgnoreCase);

            // Compute version read-only before PG commit; advance Redis strictly after CommitAsync succeeds.
            long catalogVersion = await redisRepository.GetPermissionCatalogVersion().ConfigureAwait(false);
            long currentAccountVersion = await redisRepository.GetAccountPermissionVersionAsync(accountIdAsString)
                .ConfigureAwait(false);
            long nextAccountVersion = ComputeNextAccountPermissionVersion(catalogVersion, currentAccountVersion);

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
                .CommitAsync(response, "Add/Change AccountPermissionExceptions fail")
                .ConfigureAwait(false);

            if (!commit.Succeeded)
            {
                response.Data = false;
                return;
            }

            await redisRepository
                .AdvanceAccountPermissionVersionAsync(accountIdAsString, nextAccountVersion)
                .ConfigureAwait(false);

            await HealAndBuildPermissionStateAsync(
                accountIdAsString,
                persistToRedis: true,
                accountPermissionVersionOverride: nextAccountVersion).ConfigureAwait(false);

            response.Data = true;
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [PermissionController(AccountPermissionCodes.AccountPermissionManageMany, EPermission.SystemAdministrator, EPermission.Administrator)]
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

            string[] controllerCodes = command.ControllerComponents
                .Select(x => x.ControllerCode)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            List<AccountPermissionControllerRModel>? rAccountPermissions =
                await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(controllerCodes)
                    .ConfigureAwait(false);

            Dictionary<string, AccountPermissionControllerRModel> baseControllerMap =
                BuildControllerMap(rAccountPermissions ?? []);

            if (baseControllerMap.Count != controllerCodes.Length ||
                !controllerCodes.All(baseControllerMap.ContainsKey))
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
                if (!await ApplyBatchPermissionExceptionsAsync(directAccountIds, command.ControllerComponents!, baseControllerMap)
                        .ConfigureAwait(false))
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
                    List<AccountGroupRModel>? accountGroups =
                        await accountGroupStorageAdapter.AccountGroupGetByGroupIds(
                            groupIdAsStrings, batchSize, pageIndex).ConfigureAwait(false);
                    if (accountGroups is not { Count: > 0 })
                        break;

                    Guid[] groupMemberIds = accountGroups
                        .Where(x => x.Member != Guid.Empty)
                        .Select(x => x.Member.AsDefaultGuid())
                        .Distinct()
                        .OrderBy(static id => id.ToString("D"), StringComparer.Ordinal)
                        .ToArray();

                    if (groupMemberIds.Length > 0 &&
                        !await ApplyBatchPermissionExceptionsAsync(groupMemberIds, command.ControllerComponents!, baseControllerMap)
                            .ConfigureAwait(false))
                    {
                        response.SetFail("Add/Change AccountPermissionExceptions for group fail");
                        return;
                    }

                    pageIndex++;
                }
            }

            response.Data = true;
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    private async Task<bool> ApplyBatchPermissionExceptionsAsync(
        Guid[] accountIds,
        AccountPermissionExceptionAddOrChangeManyControllerCodeCommand[] controllerComponents,
        Dictionary<string, AccountPermissionControllerRModel> baseControllerMap)
    {
        Guid[] sortedAccountIds = accountIds
            .Where(static id => id != Guid.Empty)
            .Distinct()
            .OrderBy(static id => id.ToString("D"), StringComparer.Ordinal)
            .ToArray();

        AccountPermissionException[] permissionExceptions = sortedAccountIds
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

        return await ChangePermissionAccountAsync(sortedAccountIds, permissionExceptions, baseControllerMap)
            .ConfigureAwait(false);
    }

    private async Task<bool> ChangePermissionAccountAsync(
        Guid[]? accountIds,
        AccountPermissionException[] permissionExceptions,
        Dictionary<string, AccountPermissionControllerRModel> baseControllerMap)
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
        using IDisposable accountLocks = await AccountLockPool
            .AcquireManyAsync(sortedIdStrings)
            .ConfigureAwait(false);

        List<AccountRModel>? accountsTakePermission =
            await authenticationStorageAdapter.AccountGetByIds(sortedIdStrings).ConfigureAwait(false);
        if (accountsTakePermission is not { Count: > 0 })
            return true;

        List<AccountRModel> orderedAccounts = accountsTakePermission
            .OrderBy(static a => a.Id.ToString("D"), StringComparer.Ordinal)
            .ToList();

        long catalogVersion = await redisRepository.GetPermissionCatalogVersion().ConfigureAwait(false);

        foreach (AccountRModel accountTakePermission in orderedAccounts)
        {
            string accountIdStr = accountTakePermission.Id.AsDefaultString();
            long accountMask = ToPermissionMask(accountTakePermission);
            AccountPermissionException[] accountScopedExceptions = permissionExceptions
                .Where(x => x.AccountId == accountTakePermission.Id)
                .ToArray();

            var effectiveControllerMap = new Dictionary<string, AccountPermissionControllerRModel>(
                baseControllerMap,
                StringComparer.OrdinalIgnoreCase);

            List<AccountPermissionExceptionRModel>? existingExceptions =
                await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountIdStr)
                    .ConfigureAwait(false);

            await PopulateMissingControllersAsync(existingExceptions, effectiveControllerMap).ConfigureAwait(false);

            Dictionary<string, AccountPermissionException> mergedByCode =
                MergeExistingAndIncoming(existingExceptions, accountScopedExceptions);

            (List<AccountPermissionException> changes, List<AccountPermissionException> incomingDeletes) =
                PartitionExceptionChanges(accountMask, accountScopedExceptions, effectiveControllerMap);
            (List<AccountPermissionException> survivingMerged, List<AccountPermissionException> redundantExisting) =
                PartitionExceptionChanges(accountMask, mergedByCode.Values, effectiveControllerMap);

            Dictionary<string, AccountPermissionException> deleteByCode = CombineDeletes(incomingDeletes, redundantExisting);

            Dictionary<string, bool> survivingMap = survivingMerged.ToDictionary(
                s => s.ControllerCode,
                s => s.AccessPermission == EPermissionAccessController.Enable,
                StringComparer.OrdinalIgnoreCase);

            long currentAccountVersion = await redisRepository.GetAccountPermissionVersionAsync(accountIdStr)
                .ConfigureAwait(false);
            long nextAccountVersion = ComputeNextAccountPermissionVersion(catalogVersion, currentAccountVersion);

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
                .CommitAsync(outboxResponse, "Publish permission update outbox fail")
                .ConfigureAwait(false);

            if (!commit.Succeeded)
                return false;

            await redisRepository
                .AdvanceAccountPermissionVersionAsync(accountIdStr, nextAccountVersion)
                .ConfigureAwait(false);

            await HealAndBuildPermissionStateAsync(
                accountIdStr,
                persistToRedis: true,
                accountPermissionVersionOverride: nextAccountVersion).ConfigureAwait(false);
        }

        return true;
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

        long catalogVersion = await redisRepository.GetPermissionCatalogVersion().ConfigureAwait(false);
        long effectiveAccountVersion = accountPermissionVersionOverride
            ?? await redisRepository.GetAccountPermissionVersionAsync(accountId).ConfigureAwait(false);
        long resolvedPermissionVersion = Math.Max(catalogVersion, effectiveAccountVersion);

        AccountRModel? account = await authenticationStorageAdapter.AccountGetById(accountId).ConfigureAwait(false);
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
            await accountPermissionStorageAdapter.AccountPermissionExceptionGetByAccountId(accountId)
                .ConfigureAwait(false);

        List<AccountPermissionExceptionRModel> surviving = [];
        List<AccountPermissionException> obsoleteToDelete = [];

        if (rawExceptions is { Count: > 0 })
        {
            string[] codes = rawExceptions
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

            Dictionary<string, AccountPermissionControllerRModel> controllerMap = BuildControllerMap(controllers);
            foreach (AccountPermissionExceptionRModel raw in rawExceptions)
            {
                if (!controllerMap.TryGetValue(raw.ControllerCode, out AccountPermissionControllerRModel? ctrl))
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
                await baseRepository.Delete(obsoleteToDelete).ConfigureAwait(false);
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
            await redisRepository.SetAccountPermissionState(accountId, cacheState).ConfigureAwait(false);

        return (cacheState, surviving, obsoleteToDelete.Count);
    }

    private async Task PopulateMissingControllersAsync(
        List<AccountPermissionExceptionRModel>? existingExceptions,
        Dictionary<string, AccountPermissionControllerRModel> controllerMap)
    {
        if (existingExceptions is not { Count: > 0 })
            return;

        string[] missingCodes = existingExceptions
            .Select(x => x.ControllerCode)
            .Where(c => !string.IsNullOrWhiteSpace(c) && !controllerMap.ContainsKey(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (missingCodes.Length == 0)
            return;

        List<AccountPermissionControllerRModel>? extraControllers =
            await accountPermissionStorageAdapter.AccountPermissionControllerGetByCodes(missingCodes)
                .ConfigureAwait(false);

        if (extraControllers == null)
            return;

        foreach (KeyValuePair<string, AccountPermissionControllerRModel> kvp in BuildControllerMap(extraControllers))
        {
            controllerMap[kvp.Key] = kvp.Value;
        }
    }

    private static Dictionary<string, AccountPermissionException> MergeExistingAndIncoming(
        List<AccountPermissionExceptionRModel>? existingExceptions,
        AccountPermissionException[] incomingExceptions)
    {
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

        return mergedByCode;
    }

    private static Dictionary<string, AccountPermissionException> CombineDeletes(
        List<AccountPermissionException> incomingDeletes,
        List<AccountPermissionException> redundantExisting)
    {
        var deleteByCode = new Dictionary<string, AccountPermissionException>(StringComparer.OrdinalIgnoreCase);
        foreach (AccountPermissionException del in incomingDeletes)
            deleteByCode[del.ControllerCode] = del;
        foreach (AccountPermissionException del in redundantExisting)
            deleteByCode.TryAdd(del.ControllerCode, del);
        return deleteByCode;
    }

    private static (List<AccountPermissionException> NeedChange, List<AccountPermissionException> NeedDelete)
        PartitionExceptionChanges(
            long accountMask,
            IEnumerable<AccountPermissionException> exceptions,
            IReadOnlyDictionary<string, AccountPermissionControllerRModel> controllerMap)
    {
        List<AccountPermissionException> needChange = [];
        List<AccountPermissionException> needDelete = [];

        foreach (AccountPermissionException ex in exceptions)
        {
            bool hasBaseAccess = controllerMap.TryGetValue(ex.ControllerCode, out AccountPermissionControllerRModel? ctrl)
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
}
