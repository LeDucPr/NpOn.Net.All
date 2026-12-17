using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.RedisFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using Microsoft.Extensions.Options;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public sealed record AccountTokenCacheOptions
{
    public const string SectionName = "JwtIssuer";

    [Range(1, 525_600)]
    public int AccessTokenExpiresMinutes { get; set; } = 60;

    [Range(1, 525_600)]
    public int RefreshTokenExpiresMinutes { get; set; } = 10_080;
}

public sealed record ActiveAccountSessionEntry
{
    public ActiveAccountSessionEntry()
    {
    }

    public string SessionId { get; set; } = string.Empty;
    public string? JwtId { get; set; }
    public DateTime ExpiresUtc { get; set; }
}

public interface IAccountTokenAndPermissionRedisRepository
{
    Task<bool> AddCachingPermissionException(
        string accountId,
        AccountPermissionExceptionRModel[]? accountPermissions);

    Task<string[]?> GetCachingPermissionException(string accountId);

    Task<bool> SetAccountPermissionState(string accountId, AccountPermissionExceptionCacheState state);

    Task<AccountPermissionExceptionCacheState?> GetAccountPermissionState(string accountId);

    Task<long> GetPermissionCatalogVersion();

    Task<long> BumpPermissionCatalogVersion();

    Task<bool> DeleteCachingPermissionExceptionsByAccountId(string accountId);

    Task<bool> DeleteCachingPermissionExceptionsByAccountIds(string[] accountIds);

    Task<bool> MarkSessionRevoked(string sessionId, DateTime? expiresUtc = null);

    Task<bool> MarkJwtRevoked(string jwtId, DateTime? expiresUtc = null);

    Task<bool> IsSessionRevoked(string sessionId);

    Task MarkAccountDisabled(string accountId, bool isDisabled);

    Task TrackActiveSessionAsync(string accountId, string sessionId, string? jwtId, DateTime expiresUtc);

    Task<IReadOnlyList<ActiveAccountSessionEntry>> GetActiveSessionsAsync(string accountId);

    Task RemoveActiveSessionAsync(string accountId, string sessionId);

    Task ClearActiveSessionsAsync(string accountId);

    Task<EdgeAuthSnapshotRModel> BuildEdgeAuthSnapshotAsync(CancellationToken cancellationToken = default);
}

public sealed class AccountTokenAndPermissionRedisRepository : IAccountTokenAndPermissionRedisRepository
{
    private readonly IRedisFactoryWrapper? _redisFactory;
    private readonly int _expirePermissionCacheMinutes;
    private readonly SemaphoreSlim _snapshotSyncLock = new(1, 1);

    private readonly ConcurrentDictionary<string, DateTime> _revokedTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _disabledAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, EdgeAuthPermissionOverrideRModel> _permissionOverrides =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ActiveAccountSessionEntry>> _activeSessions =
        new(StringComparer.OrdinalIgnoreCase);
    private long _localCatalogVersion = 1;

    public AccountTokenAndPermissionRedisRepository(
        IRedisFactoryWrapper? redisFactory = null,
        IOptions<AccountTokenCacheOptions>? cacheOptions = null)
    {
        _redisFactory = redisFactory;
        AccountTokenCacheOptions opts = cacheOptions?.Value ?? new AccountTokenCacheOptions();
        int baseMinutes = Math.Max(opts.RefreshTokenExpiresMinutes, opts.AccessTokenExpiresMinutes);
        _expirePermissionCacheMinutes = baseMinutes > 1 ? baseMinutes + 1 : 480;
    }

    public async Task<bool> AddCachingPermissionException(
        string accountId,
        AccountPermissionExceptionRModel[]? accountPermissions)
    {
        var state = new AccountPermissionExceptionCacheState
        {
            CatalogVersion = await GetPermissionCatalogVersion().ConfigureAwait(false),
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
        EdgeAuthPermissionOverrideRModel? overrideSnapshot = UpdateLocalOverrideSnapshot(accountId, state);

        if (_redisFactory == null)
            return true;

        try
        {
            string cacheKey = $"{AccountCachingCode.PrefixCachingAccountPermissionException}{accountId}";
            var res = await _redisFactory.SetAsBaseResult(
                cacheKey,
                JsonMode.ToJson(state),
                TimeSpan.FromMinutes(_expirePermissionCacheMinutes)).ConfigureAwait(false);

            await SyncDisabledAccountToRedisAsync(accountId, !state.IsAccountActive).ConfigureAwait(false);
            if (overrideSnapshot != null)
            {
                await SyncPermissionOverrideToRedisAsync(accountId, overrideSnapshot, remove: false).ConfigureAwait(false);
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
        if (_redisFactory == null)
            return null;

        try
        {
            var permissionExceptionCache = await _redisFactory
                .Get($"{AccountCachingCode.PrefixCachingAccountPermissionException}{accountId}")
                .ConfigureAwait(false);
            if (permissionExceptionCache == null || !permissionExceptionCache.Status)
                return null;

            string? cacheValue = permissionExceptionCache.Result.Values.FirstOrDefault()?.ValueAsObject.AsEmptyString();
            if (string.IsNullOrEmpty(cacheValue))
                return null;

            if (JsonMode.TryFromJson<AccountPermissionExceptionCacheState>(cacheValue, out var state) && state != null)
                return state;

            return null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<long> GetPermissionCatalogVersion()
    {
        if (_redisFactory != null)
        {
            try
            {
                var versionRes = await _redisFactory
                    .Get(AccountCachingCode.PermissionCatalogVersionKey)
                    .ConfigureAwait(false);
                if (versionRes is { Status: true })
                {
                    string? raw = versionRes.Result.Values.FirstOrDefault()?.ValueAsObject.AsEmptyString();
                    if (long.TryParse(raw, out long version) && version > 0)
                    {
                        Volatile.Write(ref _localCatalogVersion, version);
                        return version;
                    }
                }
            }
            catch
            {
                // Fall back to local catalog version when Redis is offline.
            }
        }

        return Volatile.Read(ref _localCatalogVersion);
    }

    public async Task<long> BumpPermissionCatalogVersion()
    {
        long current = await GetPermissionCatalogVersion().ConfigureAwait(false);
        long next = Math.Max(current + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Volatile.Write(ref _localCatalogVersion, next);

        if (_redisFactory != null)
        {
            try
            {
                await _redisFactory.SetAsBaseResult(
                    AccountCachingCode.PermissionCatalogVersionKey,
                    next.ToString(),
                    TimeSpan.FromDays(365)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore Redis failure; local catalog version remains monotonic.
            }
        }

        return next;
    }

    public async Task<bool> DeleteCachingPermissionExceptionsByAccountId(string accountId)
    {
        _permissionOverrides.TryRemove(accountId, out _);

        if (_redisFactory == null)
            return true;

        try
        {
            string cacheKey = $"{AccountCachingCode.PrefixCachingAccountPermissionException}{accountId}";
            await _redisFactory.DeleteManyAsBaseResult(cacheKey).ConfigureAwait(false);
            await SyncPermissionOverrideToRedisAsync(accountId, null, remove: true).ConfigureAwait(false);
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

        foreach (string id in accountIds)
            _permissionOverrides.TryRemove(id, out _);

        if (_redisFactory == null)
            return true;

        try
        {
            string[] cacheKeys = accountIds
                .Select(accountId => $"{AccountCachingCode.PrefixCachingAccountPermissionException}{accountId}")
                .ToArray();
            await _redisFactory.DeleteManyAsBaseResult(cacheKeys).ConfigureAwait(false);

            foreach (string id in accountIds)
            {
                await SyncPermissionOverrideToRedisAsync(id, null, remove: true).ConfigureAwait(false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> MarkSessionRevoked(string sessionId, DateTime? expiresUtc = null)
        => MarkTokenOrSessionRevokedInternal(sessionId, expiresUtc);

    public Task<bool> MarkJwtRevoked(string jwtId, DateTime? expiresUtc = null)
        => MarkTokenOrSessionRevokedInternal(jwtId, expiresUtc);

    private async Task<bool> MarkTokenOrSessionRevokedInternal(string sessionOrJwtId, DateTime? expiresUtc)
    {
        if (string.IsNullOrWhiteSpace(sessionOrJwtId))
            return false;

        DateTime effectiveExpiry = NormalizeUtc(
            expiresUtc ?? DateTime.UtcNow.AddMinutes(_expirePermissionCacheMinutes));
        _revokedTokens[sessionOrJwtId] = effectiveExpiry;

        if (_redisFactory == null)
            return true;

        try
        {
            TimeSpan ttl = effectiveExpiry > DateTime.UtcNow
                ? effectiveExpiry - DateTime.UtcNow
                : TimeSpan.FromMinutes(_expirePermissionCacheMinutes);

            string cacheKey = $"{AccountCachingCode.PrefixCachingRevokedSession}{sessionOrJwtId}";
            var res = await _redisFactory.SetAsBaseResult(cacheKey, "1", ttl).ConfigureAwait(false);
            await SyncRevokedTokenToRedisAsync(sessionOrJwtId, effectiveExpiry).ConfigureAwait(false);
            return res?.Status ?? false;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> IsSessionRevoked(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        DateTime nowUtc = DateTime.UtcNow;
        if (_revokedTokens.TryGetValue(sessionId, out DateTime expiry))
        {
            if (expiry > nowUtc)
                return true;

            _revokedTokens.TryRemove(sessionId, out _);
        }

        if (_redisFactory == null)
            return false;

        try
        {
            string cacheKey = $"{AccountCachingCode.PrefixCachingRevokedSession}{sessionId}";
            var res = await _redisFactory.Get(cacheKey).ConfigureAwait(false);
            if (res is { Status: true })
            {
                string raw = res.Result.Values.FirstOrDefault()?.ValueAsObject.AsEmptyString() ?? string.Empty;
                if (string.Equals(raw, "1", StringComparison.Ordinal))
                    return true;
            }

            Dictionary<string, DateTime>? remoteRevocations = await ReadSnapshotJsonAsync<Dictionary<string, DateTime>>(
                AccountCachingCode.RevokedSnapshotHashKey).ConfigureAwait(false);
            return remoteRevocations != null &&
                   remoteRevocations.TryGetValue(sessionId, out DateTime remoteExpiry) &&
                   NormalizeUtc(remoteExpiry) > nowUtc;
        }
        catch
        {
            return false;
        }
    }

    public async Task MarkAccountDisabled(string accountId, bool isDisabled)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return;

        string normalized = accountId.Trim();
        if (isDisabled)
            _disabledAccounts[normalized] = 1;
        else
            _disabledAccounts.TryRemove(normalized, out _);

        await SyncDisabledAccountToRedisAsync(normalized, isDisabled).ConfigureAwait(false);
    }

    public async Task TrackActiveSessionAsync(string accountId, string sessionId, string? jwtId, DateTime expiresUtc)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(sessionId))
            return;

        string normalizedAccountId = accountId.Trim();
        DateTime effectiveExpiry = NormalizeUtc(expiresUtc);

        var entry = new ActiveAccountSessionEntry
        {
            SessionId = sessionId,
            JwtId = jwtId,
            ExpiresUtc = effectiveExpiry
        };

        ConcurrentDictionary<string, ActiveAccountSessionEntry> map = _activeSessions.GetOrAdd(
            normalizedAccountId,
            static _ => new ConcurrentDictionary<string, ActiveAccountSessionEntry>(StringComparer.Ordinal));
        map[sessionId] = entry;

        if (_redisFactory == null)
            return;

        await _snapshotSyncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            List<ActiveAccountSessionEntry> merged = await LoadMergedActiveSessionsUnlockedAsync(
                normalizedAccountId, key).ConfigureAwait(false);

            merged.RemoveAll(x => string.Equals(x.SessionId, sessionId, StringComparison.Ordinal));
            if (effectiveExpiry > DateTime.UtcNow)
            {
                merged.Add(entry);
            }

            await _redisFactory.SetAsBaseResult(
                key,
                JsonMode.ToJson(merged),
                TimeSpan.FromMinutes(_expirePermissionCacheMinutes)).ConfigureAwait(false);
        }
        catch
        {
            // Keep L1 active session state intact when Redis is unavailable.
        }
        finally
        {
            _snapshotSyncLock.Release();
        }
    }

    public async Task<IReadOnlyList<ActiveAccountSessionEntry>> GetActiveSessionsAsync(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return [];

        string normalizedAccountId = accountId.Trim();
        if (_redisFactory == null)
        {
            return PruneAndGetLocalActiveSessions(normalizedAccountId);
        }

        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            return await LoadMergedActiveSessionsUnlockedAsync(normalizedAccountId, key).ConfigureAwait(false);
        }
        catch
        {
            return PruneAndGetLocalActiveSessions(normalizedAccountId);
        }
    }

    public async Task RemoveActiveSessionAsync(string accountId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(sessionId))
            return;

        string normalizedAccountId = accountId.Trim();
        if (_activeSessions.TryGetValue(normalizedAccountId, out var map))
        {
            map.TryRemove(sessionId, out _);
        }

        if (_redisFactory == null)
            return;

        await _snapshotSyncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            List<ActiveAccountSessionEntry> existing = await LoadMergedActiveSessionsUnlockedAsync(
                normalizedAccountId, key).ConfigureAwait(false);
            existing.RemoveAll(x => string.Equals(x.SessionId, sessionId, StringComparison.Ordinal));
            await _redisFactory.SetAsBaseResult(
                key,
                JsonMode.ToJson(existing),
                TimeSpan.FromMinutes(_expirePermissionCacheMinutes)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient Redis failures.
        }
        finally
        {
            _snapshotSyncLock.Release();
        }
    }

    public async Task ClearActiveSessionsAsync(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return;

        string normalizedAccountId = accountId.Trim();
        _activeSessions.TryRemove(normalizedAccountId, out _);

        if (_redisFactory == null)
            return;

        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            await _redisFactory.DeleteManyAsBaseResult(key).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient Redis failures.
        }
    }

    public async Task<EdgeAuthSnapshotRModel> BuildEdgeAuthSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DateTime nowUtc = DateTime.UtcNow;

        Dictionary<string, DateTime>? remoteRevocations = await ReadSnapshotJsonAsync<Dictionary<string, DateTime>>(
            AccountCachingCode.RevokedSnapshotHashKey).ConfigureAwait(false);
        if (remoteRevocations != null)
        {
            foreach (KeyValuePair<string, DateTime> kvp in remoteRevocations)
            {
                DateTime expiry = NormalizeUtc(kvp.Value);
                if (expiry > nowUtc)
                {
                    _revokedTokens[kvp.Key] = expiry;
                }
            }
        }

        var activeRevocations = new List<EdgeAuthRevokedTokenRModel>();
        foreach (KeyValuePair<string, DateTime> kvp in _revokedTokens)
        {
            DateTime expiry = NormalizeUtc(kvp.Value);
            if (expiry > nowUtc)
            {
                activeRevocations.Add(new EdgeAuthRevokedTokenRModel
                {
                    SessionOrJwtId = kvp.Key,
                    ExpiresUtc = expiry
                });
            }
            else
            {
                _revokedTokens.TryRemove(kvp.Key, out _);
            }
        }

        HashSet<string>? remoteDisabled = await ReadSnapshotJsonAsync<HashSet<string>>(
            AccountCachingCode.DisabledAccountsHashKey).ConfigureAwait(false);
        if (remoteDisabled != null)
        {
            foreach (string id in remoteDisabled)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    _disabledAccounts[id.Trim()] = 1;
                }
            }
        }

        Dictionary<string, EdgeAuthPermissionOverrideRModel>? remoteOverrides =
            await ReadSnapshotJsonAsync<Dictionary<string, EdgeAuthPermissionOverrideRModel>>(
                AccountCachingCode.PermissionOverridesHashKey).ConfigureAwait(false);
        if (remoteOverrides != null)
        {
            foreach (KeyValuePair<string, EdgeAuthPermissionOverrideRModel> kvp in remoteOverrides)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value != null)
                {
                    _permissionOverrides[kvp.Key] = kvp.Value;
                }
            }
        }

        long catalogVersion = await GetPermissionCatalogVersion().ConfigureAwait(false);
        return new EdgeAuthSnapshotRModel
        {
            RevokedTokens = activeRevocations,
            DisabledAccountIds = _disabledAccounts.Keys.ToList(),
            CatalogVersion = catalogVersion,
            PermissionOverrides = _permissionOverrides.Values.ToList(),
            GeneratedUtc = nowUtc
        };
    }

    private EdgeAuthPermissionOverrideRModel? UpdateLocalOverrideSnapshot(
        string accountId,
        AccountPermissionExceptionCacheState state)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return null;

        if (!state.IsAccountActive)
            _disabledAccounts[accountId] = 1;
        else
            _disabledAccounts.TryRemove(accountId, out _);

        var overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (AccountPermissionExceptionCacheItem item in state.Exceptions)
        {
            if (!string.IsNullOrWhiteSpace(item.ControllerCode))
            {
                overrides[item.ControllerCode] = item.AccessPermission == EPermissionAccessController.Enable;
            }
        }

        var snapshot = new EdgeAuthPermissionOverrideRModel
        {
            AccountId = accountId,
            PermissionVersion = state.CatalogVersion,
            Overrides = overrides
        };
        _permissionOverrides[accountId] = snapshot;
        return snapshot;
    }

    private async Task SyncRevokedTokenToRedisAsync(string sessionOrJwtId, DateTime expiryUtc)
    {
        if (_redisFactory == null)
            return;

        await _snapshotSyncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            DateTime nowUtc = DateTime.UtcNow;
            var map = await ReadSnapshotJsonAsync<Dictionary<string, DateTime>>(
                AccountCachingCode.RevokedSnapshotHashKey).ConfigureAwait(false)
                ?? new Dictionary<string, DateTime>(StringComparer.Ordinal);

            var pruned = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, DateTime> kvp in map)
            {
                DateTime normalized = NormalizeUtc(kvp.Value);
                if (normalized > nowUtc)
                {
                    pruned[kvp.Key] = normalized;
                }
            }

            foreach (KeyValuePair<string, DateTime> local in _revokedTokens)
            {
                DateTime normalized = NormalizeUtc(local.Value);
                if (normalized > nowUtc)
                {
                    pruned[local.Key] = normalized;
                }
            }

            pruned[sessionOrJwtId] = NormalizeUtc(expiryUtc);

            await _redisFactory.SetAsBaseResult(
                AccountCachingCode.RevokedSnapshotHashKey,
                JsonMode.ToJson(pruned),
                TimeSpan.FromMinutes(_expirePermissionCacheMinutes)).ConfigureAwait(false);
        }
        catch
        {
            // Keep L1 cache consistent if Redis is unreachable.
        }
        finally
        {
            _snapshotSyncLock.Release();
        }
    }

    private async Task SyncDisabledAccountToRedisAsync(string accountId, bool isDisabled)
    {
        if (_redisFactory == null)
            return;

        await _snapshotSyncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            HashSet<string> set = await ReadSnapshotJsonAsync<HashSet<string>>(
                AccountCachingCode.DisabledAccountsHashKey).ConfigureAwait(false)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var normalized = new HashSet<string>(set, StringComparer.OrdinalIgnoreCase);
            foreach (string localId in _disabledAccounts.Keys)
            {
                normalized.Add(localId);
            }

            if (isDisabled)
                normalized.Add(accountId.Trim());
            else
                normalized.Remove(accountId.Trim());

            await _redisFactory.SetAsBaseResult(
                AccountCachingCode.DisabledAccountsHashKey,
                JsonMode.ToJson(normalized),
                TimeSpan.FromDays(365)).ConfigureAwait(false);
        }
        catch
        {
            // Keep L1 cache consistent if Redis is unreachable.
        }
        finally
        {
            _snapshotSyncLock.Release();
        }
    }

    private async Task SyncPermissionOverrideToRedisAsync(
        string accountId,
        EdgeAuthPermissionOverrideRModel? snapshot,
        bool remove)
    {
        if (_redisFactory == null)
            return;

        await _snapshotSyncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var map = await ReadSnapshotJsonAsync<Dictionary<string, EdgeAuthPermissionOverrideRModel>>(
                AccountCachingCode.PermissionOverridesHashKey).ConfigureAwait(false)
                ?? new Dictionary<string, EdgeAuthPermissionOverrideRModel>(StringComparer.OrdinalIgnoreCase);

            var merged = new Dictionary<string, EdgeAuthPermissionOverrideRModel>(map, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, EdgeAuthPermissionOverrideRModel> local in _permissionOverrides)
            {
                merged[local.Key] = local.Value;
            }

            if (remove)
                merged.Remove(accountId);
            else if (snapshot != null)
                merged[accountId] = snapshot;

            await _redisFactory.SetAsBaseResult(
                AccountCachingCode.PermissionOverridesHashKey,
                JsonMode.ToJson(merged),
                TimeSpan.FromMinutes(_expirePermissionCacheMinutes)).ConfigureAwait(false);
        }
        catch
        {
            // Keep L1 cache consistent if Redis is unreachable.
        }
        finally
        {
            _snapshotSyncLock.Release();
        }
    }

    private async Task<List<ActiveAccountSessionEntry>> LoadMergedActiveSessionsUnlockedAsync(
        string accountId,
        string redisKey)
    {
        DateTime nowUtc = DateTime.UtcNow;
        var merged = new Dictionary<string, ActiveAccountSessionEntry>(StringComparer.Ordinal);

        List<ActiveAccountSessionEntry>? remote = await ReadSnapshotJsonAsync<List<ActiveAccountSessionEntry>>(redisKey)
            .ConfigureAwait(false);
        if (remote != null)
        {
            foreach (ActiveAccountSessionEntry item in remote)
            {
                if (!string.IsNullOrWhiteSpace(item.SessionId) && NormalizeUtc(item.ExpiresUtc) > nowUtc)
                {
                    merged[item.SessionId] = item with { ExpiresUtc = NormalizeUtc(item.ExpiresUtc) };
                }
            }
        }

        foreach (ActiveAccountSessionEntry local in PruneAndGetLocalActiveSessions(accountId))
        {
            merged[local.SessionId] = local;
        }

        return merged.Values.ToList();
    }

    private List<ActiveAccountSessionEntry> PruneAndGetLocalActiveSessions(string accountId)
    {
        if (!_activeSessions.TryGetValue(accountId, out var map))
            return [];

        DateTime nowUtc = DateTime.UtcNow;
        var result = new List<ActiveAccountSessionEntry>();
        foreach (KeyValuePair<string, ActiveAccountSessionEntry> kvp in map)
        {
            if (NormalizeUtc(kvp.Value.ExpiresUtc) > nowUtc)
                result.Add(kvp.Value);
            else
                map.TryRemove(kvp.Key, out _);
        }

        return result;
    }

    private async Task<T?> ReadSnapshotJsonAsync<T>(string key) where T : class
    {
        if (_redisFactory == null)
            return null;

        try
        {
            var res = await _redisFactory.Get(key).ConfigureAwait(false);
            if (res is not { Status: true })
                return null;

            string? raw = res.Result.Values.FirstOrDefault()?.ValueAsObject.AsEmptyString();
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            return JsonMode.TryFromJson<T>(raw, out T? parsed) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
}
