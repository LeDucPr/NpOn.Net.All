using System.Globalization;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.NpOn.RedisExtCm.Results;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using StackExchange.Redis;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public sealed partial class AccountTokenAndPermissionRedisRepository
{
    public async Task<bool> AddCachingPermissionException(
        string accountId,
        AccountPermissionExceptionRModel[]? accountPermissions)
    {
        long catalogVersion = await GetPermissionCatalogVersion().ConfigureAwait(false);
        long accountVersion = await GetAccountPermissionVersionAsync(accountId).ConfigureAwait(false);
        var state = new AccountPermissionExceptionCacheState
        {
            CatalogVersion = catalogVersion,
            PermissionVersion = Math.Max(catalogVersion, accountVersion),
            BasePermissionMask = 0,
            IsAccountActive = true,
            Exceptions = accountPermissions == null
                ? []
                : accountPermissions.Select(x => new AccountPermissionExceptionCacheItem
                {
                    ControllerCode = x.ControllerCode,
                    AccessPermission = x.AccessPermission
                }).ToList()
        };

        return await SetAccountPermissionState(accountId, state).ConfigureAwait(false);
    }

    public async Task<string[]?> GetCachingPermissionException(string accountId)
    {
        var state = await GetAccountPermissionState(accountId).ConfigureAwait(false);
        return state?.Exceptions.Select(x => x.ControllerCode).ToArray();
    }

    public async Task<bool> SetAccountPermissionState(string accountId, AccountPermissionExceptionCacheState state)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return false;

        string normalizedId = accountId.Trim();
        long effectiveVersion = Math.Max(state.CatalogVersion, state.PermissionVersion);
        var normalizedState = state with { PermissionVersion = effectiveVersion };
        EdgeAuthPermissionOverrideRModel overrideSnapshot = ToOverrideSnapshot(normalizedId, normalizedState);

        if (_redisFactory == null)
        {
            _noRedisStore.PermissionStates[normalizedId] = normalizedState;
            if (!normalizedState.IsAccountActive)
                _noRedisStore.DisabledAccounts[normalizedId] = 1;
            else
                _noRedisStore.DisabledAccounts.TryRemove(normalizedId, out _);
            _noRedisStore.PermissionOverrides[normalizedId] = overrideSnapshot;
            if (effectiveVersion > 0)
            {
                _noRedisStore.AccountVersions.AddOrUpdate(
                    normalizedId,
                    effectiveVersion,
                    (_, existing) => Math.Max(existing, effectiveVersion));
            }
            return true;
        }

        try
        {
            string cacheKey = $"{AccountCachingCode.PrefixCachingAccountPermissionException}{normalizedId}";
            INpOnWrapperResult? res = await _redisFactory.SetAsBaseResult(
                cacheKey,
                JsonMode.ToJson(normalizedState),
                TimeSpan.FromMinutes(_expirePermissionCacheMinutes)).ConfigureAwait(false);

            await MarkAccountDisabled(normalizedId, !normalizedState.IsAccountActive).ConfigureAwait(false);

            await _redisFactory.HashSetEntryAsync(
                AccountCachingCode.PermissionOverridesHashKey,
                normalizedId,
                JsonMode.ToJson(overrideSnapshot)).ConfigureAwait(false);

            if (effectiveVersion > 0)
            {
                long storedVer = await GetAccountPermissionVersionAsync(normalizedId).ConfigureAwait(false);
                if (effectiveVersion > storedVer)
                {
                    await _redisFactory.HashSetEntryAsync(
                        AccountCachingCode.AccountPermissionVersionsHashKey,
                        normalizedId,
                        effectiveVersion.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                }
            }

            return res?.Status ?? false;
        }
        catch
        {
            return false;
        }
    }

    public async Task<AccountPermissionExceptionCacheState?> GetAccountPermissionState(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return null;

        string normalizedId = accountId.Trim();
        if (_redisFactory == null)
            return _noRedisStore.PermissionStates.GetValueOrDefault(normalizedId);

        try
        {
            RedisValueWrapper? res = await _redisFactory
                .Get($"{AccountCachingCode.PrefixCachingAccountPermissionException}{normalizedId}")
                .ConfigureAwait(false);
            if (res is not { Status: true })
                return null;

            string? cacheValue = res.As<string>();
            if (string.IsNullOrWhiteSpace(cacheValue))
                return null;

            return JsonMode.TryFromJson<AccountPermissionExceptionCacheState>(cacheValue, out var state)
                ? state
                : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<long> GetPermissionCatalogVersion()
    {
        if (_redisFactory == null)
            return Interlocked.Read(ref _noRedisStore.CatalogVersion);

        try
        {
            RedisValueWrapper? versionRes = await _redisFactory
                .Get(AccountCachingCode.PermissionCatalogVersionKey)
                .ConfigureAwait(false);

            if (versionRes is { Status: true })
            {
                long parsed = versionRes.As<long>();
                if (parsed > 0)
                {
                    UpdateLastKnownCatalogVersion(parsed);
                    return parsed;
                }
            }

            if (versionRes == null || IsRedisNullResult(versionRes))
            {
                long floor = Math.Max(
                    Interlocked.Read(ref _lastKnownCatalogVersion),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                await _redisFactory.SetIfNotExistsAsync(
                    AccountCachingCode.PermissionCatalogVersionKey,
                    floor.ToString(CultureInfo.InvariantCulture),
                    PersistentMetaTtl).ConfigureAwait(false);

                RedisValueWrapper? reRead = await _redisFactory
                    .Get(AccountCachingCode.PermissionCatalogVersionKey)
                    .ConfigureAwait(false);
                if (reRead is { Status: true } && reRead.As<long>() is long resolved && resolved > 0)
                {
                    UpdateLastKnownCatalogVersion(resolved);
                    return resolved;
                }

                UpdateLastKnownCatalogVersion(floor);
                return floor;
            }
        }
        catch
        {
            // Fall through to monotonic local floor on transient Redis errors.
        }

        return Math.Max(1L, Interlocked.Read(ref _lastKnownCatalogVersion));
    }

    public async Task<long> BumpPermissionCatalogVersion()
    {
        if (_redisFactory == null)
        {
            return Interlocked.Increment(ref _noRedisStore.CatalogVersion);
        }

        try
        {
            await GetPermissionCatalogVersion().ConfigureAwait(false);
            RedisValueWrapper? incRes = await _redisFactory
                .StringIncrementAsync(AccountCachingCode.PermissionCatalogVersionKey, 1L, PersistentMetaTtl)
                .ConfigureAwait(false);

            if (incRes is { Status: true } && incRes.As<long>() is long next && next > 0)
            {
                UpdateLastKnownCatalogVersion(next);
                return next;
            }
        }
        catch
        {
            // Fall back to local monotonic bump when Redis is unreachable.
        }

        return Interlocked.Increment(ref _lastKnownCatalogVersion);
    }

    public async Task<long> AdvancePermissionCatalogVersionAsync(
        long minimumVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_redisFactory == null)
        {
            long current;
            long updated;
            do
            {
                current = Interlocked.Read(ref _noRedisStore.CatalogVersion);
                updated = Math.Max(current, minimumVersion);
                if (updated == current)
                    return current;
            } while (Interlocked.CompareExchange(ref _noRedisStore.CatalogVersion, updated, current) != current);

            return updated;
        }

        try
        {
            long current = await GetPermissionCatalogVersion().ConfigureAwait(false);
            if (current >= minimumVersion)
                return current;

            long delta = minimumVersion - current;
            RedisValueWrapper? incRes = await _redisFactory
                .StringIncrementAsync(AccountCachingCode.PermissionCatalogVersionKey, delta, PersistentMetaTtl)
                .ConfigureAwait(false);

            if (incRes is { Status: true } && incRes.As<long>() is long resolved && resolved > 0)
            {
                UpdateLastKnownCatalogVersion(resolved);
                return resolved;
            }
        }
        catch
        {
            // Fall back to monotonic local tracking on transient Redis outage.
        }

        UpdateLastKnownCatalogVersion(minimumVersion);
        return Math.Max(minimumVersion, Interlocked.Read(ref _lastKnownCatalogVersion));
    }

    public async Task<long> GetAccountPermissionVersionAsync(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return 0;

        string normalizedId = accountId.Trim();
        if (_redisFactory == null)
            return _noRedisStore.AccountVersions.GetValueOrDefault(normalizedId, 0L);

        try
        {
            RedisValueWrapper? res = await _redisFactory
                .HashGetAsync(AccountCachingCode.AccountPermissionVersionsHashKey, normalizedId)
                .ConfigureAwait(false);
            if (res is { Status: true } && res.As<long>() is long parsed && parsed > 0)
                return parsed;
        }
        catch
        {
            // Ignore transient Redis error; caller floors against catalogVersion.
        }

        return 0;
    }

    public async Task<long> BumpAccountPermissionVersionAsync(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return await GetPermissionCatalogVersion().ConfigureAwait(false);

        long catalogVer = await GetPermissionCatalogVersion().ConfigureAwait(false);
        long prev = await GetAccountPermissionVersionAsync(accountId).ConfigureAwait(false);
        long next = Math.Max(Math.Max(catalogVer, prev) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        return await AdvanceAccountPermissionVersionAsync(accountId, next).ConfigureAwait(false);
    }

    public async Task<long> AdvanceAccountPermissionVersionAsync(
        string accountId,
        long minimumVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(accountId))
            return await AdvancePermissionCatalogVersionAsync(minimumVersion, cancellationToken).ConfigureAwait(false);

        string normalizedId = accountId.Trim();
        long catalogVer = await GetPermissionCatalogVersion().ConfigureAwait(false);
        long target = Math.Max(catalogVer, minimumVersion);

        if (_redisFactory == null)
        {
            return _noRedisStore.AccountVersions.AddOrUpdate(
                normalizedId,
                target,
                (_, prev) => Math.Max(prev, target));
        }

        long prevRemote = await GetAccountPermissionVersionAsync(normalizedId).ConfigureAwait(false);
        long effective = Math.Max(prevRemote, target);
        if (effective > prevRemote)
        {
            try
            {
                await _redisFactory.HashSetEntryAsync(
                    AccountCachingCode.AccountPermissionVersionsHashKey,
                    normalizedId,
                    effective.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            }
            catch
            {
                // Return computed monotonic version even if Redis write transiently fails.
            }
        }

        return effective;
    }

    public async Task<bool> DeleteCachingPermissionExceptionsByAccountId(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return true;

        string normalizedId = accountId.Trim();
        if (_redisFactory == null)
        {
            _noRedisStore.PermissionStates.TryRemove(normalizedId, out _);
            _noRedisStore.PermissionOverrides.TryRemove(normalizedId, out _);
            return true;
        }

        try
        {
            string cacheKey = $"{AccountCachingCode.PrefixCachingAccountPermissionException}{normalizedId}";
            await _redisFactory.DeleteManyAsBaseResult(cacheKey).ConfigureAwait(false);
            await _redisFactory.HashDeleteAsync(AccountCachingCode.PermissionOverridesHashKey, normalizedId)
                .ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> DeleteCachingPermissionExceptionsByAccountIds(string[] accountIds)
    {
        if (accountIds is not { Length: > 0 })
            return true;

        string[] normalizedIds = accountIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalizedIds.Length == 0)
            return true;

        if (_redisFactory == null)
        {
            foreach (string id in normalizedIds)
            {
                _noRedisStore.PermissionStates.TryRemove(id, out _);
                _noRedisStore.PermissionOverrides.TryRemove(id, out _);
            }
            return true;
        }

        try
        {
            string[] cacheKeys = normalizedIds
                .Select(static id => $"{AccountCachingCode.PrefixCachingAccountPermissionException}{id}")
                .ToArray();
            await _redisFactory.DeleteManyAsBaseResult(cacheKeys).ConfigureAwait(false);
            await _redisFactory.HashDeleteAsync(AccountCachingCode.PermissionOverridesHashKey, normalizedIds)
                .ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<string>> GetOverrideAccountIdsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_redisFactory == null)
        {
            return _noRedisStore.PermissionOverrides.Keys
                .Union(_noRedisStore.AccountVersions.Keys, StringComparer.OrdinalIgnoreCase)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var accountIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            RedisHashWrapper? ovrRes = await _redisFactory
                .HashGetAllAsync(AccountCachingCode.PermissionOverridesHashKey)
                .ConfigureAwait(false);
            if (ovrRes is { Status: true } && ovrRes.Parent is { Length: > 0 })
            {
                foreach (HashEntry entry in ovrRes.Parent)
                {
                    string key = entry.Name.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(key))
                        accountIds.Add(key);
                }
            }

            RedisHashWrapper? verRes = await _redisFactory
                .HashGetAllAsync(AccountCachingCode.AccountPermissionVersionsHashKey)
                .ConfigureAwait(false);
            if (verRes is { Status: true } && verRes.Parent is { Length: > 0 })
            {
                foreach (HashEntry entry in verRes.Parent)
                {
                    string key = entry.Name.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(key))
                        accountIds.Add(key);
                }
            }
        }
        catch
        {
            // Return best-effort keys collected before transient Redis error.
        }

        return accountIds.ToList();
    }
}
