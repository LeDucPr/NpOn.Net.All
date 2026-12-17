using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

public interface IAccountAuthSnapshotStore
{
    Task<EdgeAuthSnapshotRModel> GetSnapshotAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Cold-start resilient Edge auth snapshot store reading atomic Redis primitives first
/// and falling back to PostgreSQL (<c>account_permission_exception_get_all_active</c>,
/// <c>account_get_disabled_ids</c>) with atomic Redis backfill when cold or evicted.
/// </summary>
public sealed class AccountAuthSnapshotStore(
    IAccountTokenAndPermissionRedisRepository redisRepository,
    IAccountPermissionStorageAdapter permissionStorageAdapter,
    IAuthenticationStorageAdapter authenticationStorageAdapter,
    ILogger<AccountAuthSnapshotStore>? logger = null) : IAccountAuthSnapshotStore
{
    private readonly SemaphoreSlim _coldStartLock = new(1, 1);
    private readonly ILogger<AccountAuthSnapshotStore> _logger =
        logger ?? NullLogger<AccountAuthSnapshotStore>.Instance;

    public async Task<EdgeAuthSnapshotRModel> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTime snapshotStartedUtc = DateTime.UtcNow;

        if (await redisRepository.IsSnapshotHydratedAsync(cancellationToken).ConfigureAwait(false))
        {
            return await redisRepository.BuildEdgeAuthSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }

        await _coldStartLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await redisRepository.IsSnapshotHydratedAsync(cancellationToken).ConfigureAwait(false))
            {
                return await redisRepository.BuildEdgeAuthSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }

            List<AccountPermissionExceptionRModel>? activeExceptions =
                await permissionStorageAdapter.AccountPermissionExceptionGetAllActive().ConfigureAwait(false);
            List<AccountRModel>? disabledAccounts =
                await authenticationStorageAdapter.AccountGetDisabledIds().ConfigureAwait(false);

            if (activeExceptions == null || disabledAccounts == null)
            {
                _logger.LogWarning(
                    "Cold-start Postgres fallback returned incomplete data (ExceptionsNull={ExcNull}, DisabledNull={DisNull}); skipping hydration sentinel.",
                    activeExceptions == null,
                    disabledAccounts == null);
                return await redisRepository.BuildEdgeAuthSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }

            long catalogVersion = await redisRepository.GetPermissionCatalogVersion().ConfigureAwait(false);

            List<string> disabledIds = disabledAccounts
                .Where(static a => a.Id != Guid.Empty)
                .Select(static a => a.Id.ToString("D"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var overridesByAccount = new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase);
            foreach (AccountPermissionExceptionRModel exc in activeExceptions)
            {
                if (exc.AccountId == Guid.Empty || string.IsNullOrWhiteSpace(exc.ControllerCode))
                    continue;

                string accId = exc.AccountId.ToString("D");
                if (!overridesByAccount.TryGetValue(accId, out Dictionary<string, bool>? map))
                {
                    map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    overridesByAccount[accId] = map;
                }

                map[exc.ControllerCode] = exc.AccessPermission == EPermissionAccessController.Enable;
            }

            var overrideModels = new List<EdgeAuthPermissionOverrideRModel>(overridesByAccount.Count);
            foreach (KeyValuePair<string, Dictionary<string, bool>> kvp in overridesByAccount)
            {
                long accountVer = await redisRepository.GetAccountPermissionVersionAsync(kvp.Key).ConfigureAwait(false);
                overrideModels.Add(new EdgeAuthPermissionOverrideRModel
                {
                    AccountId = kvp.Key,
                    PermissionVersion = Math.Max(catalogVersion, accountVer),
                    Overrides = kvp.Value
                });
            }

            bool backfilled = await redisRepository.BackfillEdgeAuthSnapshotAsync(
                disabledIds,
                overrideModels,
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "AccountAuthSnapshotStore hydrated from PostgreSQL: DisabledAccounts={DisabledCount}, OverrideAccounts={OverrideCount}, RedisBackfilled={Backfilled}.",
                disabledIds.Count,
                overrideModels.Count,
                backfilled);

            if (await redisRepository.IsRedisReachableAsync(cancellationToken).ConfigureAwait(false))
            {
                return await redisRepository.BuildEdgeAuthSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }

            long sequence = await redisRepository.NextSnapshotSequenceAsync(cancellationToken).ConfigureAwait(false);
            return new EdgeAuthSnapshotRModel
            {
                RevokedTokens = [],
                DisabledAccountIds = disabledIds,
                CatalogVersion = catalogVersion,
                PermissionOverrides = overrideModels,
                GeneratedUtc = snapshotStartedUtc,
                SnapshotSequence = sequence
            };
        }
        finally
        {
            _coldStartLock.Release();
        }
    }
}
