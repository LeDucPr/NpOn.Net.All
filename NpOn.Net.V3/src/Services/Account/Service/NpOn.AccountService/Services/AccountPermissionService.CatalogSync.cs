using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Security.EdgeSync;
using NpOn.Security.EdgeSync.Services;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

public sealed partial class AccountPermissionService
{
    private const int MaxConcurrentHealOperations = 8;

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

            var allBitmaskChangedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (IGrouping<string, AccountPermissionControllerAddOrChangeCommand> group in hostGroups)
            {
                string hostCode = group.Key;
                List<string> hostBitmaskChangedCodes;

                // Hold bounded host stripe lock ONLY for the DB comparison + PG Saga commit (no N+1 healing under lock).
                using (await HostCatalogLockPool.AcquireAsync(hostCode).ConfigureAwait(false))
                {
                    AccountPermissionControllerAddOrChangeCommand[] sortedCommands = group
                        .GroupBy(static c => c.Code, StringComparer.OrdinalIgnoreCase)
                        .Select(static g => g.Last())
                        .OrderBy(static c => c.Code, StringComparer.Ordinal)
                        .ToArray();

                    if (sortedCommands.Length == 0)
                        continue;

                    Guid computedVersionId = ResolveBatchVersionId(hostCode, sortedCommands);

                    List<AccountPermissionControllerRModel>? existingRows =
                        await accountPermissionStorageAdapter.AccountPermissionControllerGetByHostCode(hostCode)
                            .ConfigureAwait(false);

                    if (existingRows != null &&
                        existingRows.Count == sortedCommands.Length &&
                        existingRows.All(r => r.VersionId == computedVersionId))
                    {
                        continue;
                    }

                    Dictionary<string, AccountPermissionControllerRModel> existingByCode =
                        BuildControllerMap(existingRows ?? []);

                    hostBitmaskChangedCodes = [];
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
                                hostBitmaskChangedCodes.Add(cmd.Code);
                            }
                        }
                    }

                    var saga = baseRepository
                        .WithSaga(IndexerMode.CreateGuidV7(), sagaRuntimeAccessor)
                        .WithLock($"perm_catalog:{hostCode}")
                        .Merge(domainsToUpsert);

                    long? pendingCatalogVersion = null;
                    if (hostBitmaskChangedCodes.Count > 0)
                    {
                        long currentCatalogVersion = await redisRepository.GetPermissionCatalogVersion()
                            .ConfigureAwait(false);
                        pendingCatalogVersion = currentCatalogVersion + 1;

                        var permissionUpdated = new PermissionUpdatedEvent
                        {
                            EventId = IndexerMode.CreateGuidV7(),
                            AccountId = null,
                            PermissionVersion = pendingCatalogVersion.Value,
                            CatalogVersion = pendingCatalogVersion.Value,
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

                    var commit = await saga.CommitAsync(response, "Sync AccountPermissionControllers fail")
                        .ConfigureAwait(false);
                    if (!commit.Succeeded)
                    {
                        response.Data = false;
                        return;
                    }

                    // Mutate Redis catalog version STRICTLY AFTER PostgreSQL Saga commits.
                    if (pendingCatalogVersion.HasValue)
                    {
                        await redisRepository
                            .AdvancePermissionCatalogVersionAsync(pendingCatalogVersion.Value)
                            .ConfigureAwait(false);
                    }
                }

                foreach (string code in hostBitmaskChangedCodes)
                {
                    allBitmaskChangedCodes.Add(code);
                }
            }

            // Reconcile DB and refresh cached override accounts OUTSIDE host catalog locks with bounded parallelism.
            if (allBitmaskChangedCodes.Count > 0)
            {
                await accountPermissionStorageAdapter
                    .AccountPermissionExceptionsReconcileByControllerCodes(allBitmaskChangedCodes.ToArray())
                    .ConfigureAwait(false);

                await HealOverrideAccountsBoundedAsync().ConfigureAwait(false);
            }

            response.Data = true;
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [InterServiceOnly]
    public async Task<CommonResponse<bool>> ClearOldControllersVersion(
        AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand command)
    {
        return await CommonProcess<bool>(async response =>
        {
            if (!await accountPermissionStorageAdapter.AccountPermissionExceptionDeleteOldVersionByHostCode(
                    command.HostCode, command.VersionId.AsDefaultString()).ConfigureAwait(false))
            {
                response.Data = false;
                response.SetFail("ClearOldControllersVersion fail");
                return;
            }

            await accountPermissionStorageAdapter.AccountPermissionExceptionDeleteOrphaned().ConfigureAwait(false);

            // Compute next catalog version read-only before Saga commit; advance Redis strictly after commit succeeds.
            long currentCatalogVersion = await redisRepository.GetPermissionCatalogVersion().ConfigureAwait(false);
            long nextCatalogVersion = currentCatalogVersion + 1;

            var catalogBumpEvent = new PermissionUpdatedEvent
            {
                EventId = IndexerMode.CreateGuidV7(),
                AccountId = null,
                PermissionVersion = nextCatalogVersion,
                CatalogVersion = nextCatalogVersion,
                IsCatalogBump = true,
                OccurredUtc = DateTime.UtcNow
            };

            var commit = await baseRepository
                .WithSaga(IndexerMode.CreateGuidV7(), sagaRuntimeAccessor)
                .WithLock($"perm_catalog:{command.HostCode}")
                .PublishOutboxEvent(
                    nameof(PermissionUpdatedEvent),
                    "catalog",
                    catalogBumpEvent,
                    preVersion: 0,
                    postVersion: 1)
                .CommitAsync(response, "ClearOldControllersVersion outbox fail")
                .ConfigureAwait(false);

            if (!commit.Succeeded)
            {
                response.Data = false;
                return;
            }

            await redisRepository.AdvancePermissionCatalogVersionAsync(nextCatalogVersion).ConfigureAwait(false);

            response.Data = true;
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    private async Task HealOverrideAccountsBoundedAsync()
    {
        IReadOnlyList<string> overrideAccountIds = await redisRepository.GetOverrideAccountIdsAsync()
            .ConfigureAwait(false);
        if (overrideAccountIds.Count == 0)
            return;

        await Parallel.ForEachAsync(
            overrideAccountIds,
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentHealOperations },
            async (accId, _) =>
            {
                await HealAndBuildPermissionStateAsync(accId, persistToRedis: true).ConfigureAwait(false);
            }).ConfigureAwait(false);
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
}
