using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.DbFactories.NpOn.RedisFactory;
using Common.Infrastructures.NpOn.RedisExtCm.Results;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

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

    Task<long> GetAccountPermissionVersionAsync(string accountId);

    Task<long> BumpAccountPermissionVersionAsync(string accountId);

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

    Task<bool> IsSnapshotHydratedAsync(CancellationToken cancellationToken = default);

    Task<bool> IsRedisReachableAsync(CancellationToken cancellationToken = default);

    Task<bool> BackfillEdgeAuthSnapshotAsync(
        IReadOnlyList<string> disabledAccountIds,
        IReadOnlyList<EdgeAuthPermissionOverrideRModel> overrides,
        CancellationToken cancellationToken = default);

    Task<long> NextSnapshotSequenceAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetOverrideAccountIdsAsync(CancellationToken cancellationToken = default);

    Task<IDisposable?> TryAcquireDistributedLockAsync(
        string lockKey,
        TimeSpan ttl,
        TimeSpan? waitTimeout = null,
        CancellationToken cancellationToken = default);

    Task<EdgeAuthSnapshotRModel> BuildEdgeAuthSnapshotAsync(CancellationToken cancellationToken = default);
}

public sealed class AccountTokenAndPermissionRedisRepository : IAccountTokenAndPermissionRedisRepository
{
    private static readonly TimeSpan PersistentMetaTtl = TimeSpan.FromDays(3650);

    private readonly IRedisFactoryWrapper? _redisFactory;
    private readonly int _expirePermissionCacheMinutes;
    private long _lastKnownCatalogVersion = 1;

    // Used ONLY when _redisFactory is null (unit tests running without Redis/Dragonfly).
    private readonly InMemoryNoRedisStore _noRedisStore = new();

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
            long nextLocal = Interlocked.Increment(ref _noRedisStore.CatalogVersion);
            return nextLocal;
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

        string normalizedId = accountId.Trim();
        long catalogVer = await GetPermissionCatalogVersion().ConfigureAwait(false);

        if (_redisFactory == null)
        {
            return _noRedisStore.AccountVersions.AddOrUpdate(
                normalizedId,
                _ => Math.Max(catalogVer + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                (_, prev) => Math.Max(Math.Max(catalogVer, prev) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }

        long prevRemote = await GetAccountPermissionVersionAsync(normalizedId).ConfigureAwait(false);
        long next = Math.Max(Math.Max(catalogVer, prevRemote) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        try
        {
            await _redisFactory.HashSetEntryAsync(
                AccountCachingCode.AccountPermissionVersionsHashKey,
                normalizedId,
                next.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }
        catch
        {
            // Return computed monotonic version even if Redis write transiently fails.
        }

        return next;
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

    public Task<bool> MarkSessionRevoked(string sessionId, DateTime? expiresUtc = null)
        => MarkTokenOrSessionRevokedInternal(sessionId, expiresUtc);

    public Task<bool> MarkJwtRevoked(string jwtId, DateTime? expiresUtc = null)
        => MarkTokenOrSessionRevokedInternal(jwtId, expiresUtc);

    private async Task<bool> MarkTokenOrSessionRevokedInternal(string sessionOrJwtId, DateTime? expiresUtc)
    {
        if (string.IsNullOrWhiteSpace(sessionOrJwtId))
            return false;

        string normalized = sessionOrJwtId.Trim();
        DateTime nowUtc = DateTime.UtcNow;
        DateTime effectiveExpiry = NormalizeUtc(
            expiresUtc ?? nowUtc.AddMinutes(_expirePermissionCacheMinutes));

        if (_redisFactory == null)
        {
            _noRedisStore.RevokedTokens[normalized] = effectiveExpiry;
            return true;
        }

        try
        {
            TimeSpan ttl = effectiveExpiry > nowUtc
                ? effectiveExpiry - nowUtc
                : TimeSpan.FromMinutes(1);
            long expiryUnixSec = new DateTimeOffset(effectiveExpiry, TimeSpan.Zero).ToUnixTimeSeconds();

            string cacheKey = $"{AccountCachingCode.PrefixCachingRevokedSession}{normalized}";
            INpOnWrapperResult? res = await _redisFactory
                .SetAsBaseResult(cacheKey, expiryUnixSec.ToString(CultureInfo.InvariantCulture), ttl)
                .ConfigureAwait(false);

            await _redisFactory
                .SortedSetAddAsync(AccountCachingCode.RevokedZSetKey, normalized, expiryUnixSec)
                .ConfigureAwait(false);

            await _redisFactory
                .HashSetEntryAsync(
                    AccountCachingCode.RevokedExpiriesHashKey,
                    normalized,
                    expiryUnixSec.ToString(CultureInfo.InvariantCulture))
                .ConfigureAwait(false);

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

        string normalized = sessionId.Trim();
        DateTime nowUtc = DateTime.UtcNow;

        if (_redisFactory == null)
        {
            if (_noRedisStore.RevokedTokens.TryGetValue(normalized, out DateTime expiry))
            {
                if (expiry > nowUtc)
                    return true;
                _noRedisStore.RevokedTokens.TryRemove(normalized, out _);
            }
            return false;
        }

        try
        {
            string cacheKey = $"{AccountCachingCode.PrefixCachingRevokedSession}{normalized}";
            RedisValueWrapper? res = await _redisFactory.Get(cacheKey).ConfigureAwait(false);
            if (res is { Status: true })
            {
                string? raw = res.As<string>();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    if (string.Equals(raw, "1", StringComparison.Ordinal))
                        return true;
                    if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expSec) &&
                        expSec > new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds())
                        return true;
                }
            }

            RedisValueWrapper? hashRes = await _redisFactory
                .HashGetAsync(AccountCachingCode.RevokedExpiriesHashKey, normalized)
                .ConfigureAwait(false);
            if (hashRes is { Status: true } && hashRes.As<long>() is long hashExpSec)
            {
                return hashExpSec > new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds();
            }

            return false;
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

        string normalizedId = accountId.Trim();
        if (_redisFactory == null)
        {
            if (isDisabled)
                _noRedisStore.DisabledAccounts[normalizedId] = 1;
            else
                _noRedisStore.DisabledAccounts.TryRemove(normalizedId, out _);
            return;
        }

        try
        {
            if (isDisabled)
                await _redisFactory.SetAddAsync(AccountCachingCode.DisabledSetKey, normalizedId).ConfigureAwait(false);
            else
                await _redisFactory.SetRemoveAsync(AccountCachingCode.DisabledSetKey, normalizedId).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient Redis error; Postgres + Outbox remains authoritative.
        }
    }

    public async Task TrackActiveSessionAsync(string accountId, string sessionId, string? jwtId, DateTime expiresUtc)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(sessionId))
            return;

        string normalizedAccountId = accountId.Trim();
        string normalizedSessionId = sessionId.Trim();
        DateTime effectiveExpiry = NormalizeUtc(expiresUtc);

        var entry = new ActiveAccountSessionEntry
        {
            SessionId = normalizedSessionId,
            JwtId = jwtId,
            ExpiresUtc = effectiveExpiry
        };

        if (_redisFactory == null)
        {
            ConcurrentDictionary<string, ActiveAccountSessionEntry> map = _noRedisStore.ActiveSessions.GetOrAdd(
                normalizedAccountId,
                static _ => new ConcurrentDictionary<string, ActiveAccountSessionEntry>(StringComparer.Ordinal));
            if (effectiveExpiry > DateTime.UtcNow)
                map[normalizedSessionId] = entry;
            else
                map.TryRemove(normalizedSessionId, out _);
            return;
        }

        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            if (effectiveExpiry > DateTime.UtcNow)
            {
                await _redisFactory.HashSetEntryAsync(
                    key,
                    normalizedSessionId,
                    JsonMode.ToJson(entry),
                    TimeSpan.FromMinutes(_expirePermissionCacheMinutes)).ConfigureAwait(false);
            }
            else
            {
                await _redisFactory.HashDeleteAsync(key, normalizedSessionId).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore transient Redis failure.
        }
    }

    public async Task<IReadOnlyList<ActiveAccountSessionEntry>> GetActiveSessionsAsync(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return [];

        string normalizedAccountId = accountId.Trim();
        DateTime nowUtc = DateTime.UtcNow;

        if (_redisFactory == null)
        {
            if (!_noRedisStore.ActiveSessions.TryGetValue(normalizedAccountId, out var map))
                return [];

            var list = new List<ActiveAccountSessionEntry>();
            foreach (KeyValuePair<string, ActiveAccountSessionEntry> kvp in map)
            {
                if (NormalizeUtc(kvp.Value.ExpiresUtc) > nowUtc)
                    list.Add(kvp.Value);
                else
                    map.TryRemove(kvp.Key, out _);
            }
            return list;
        }

        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            RedisHashWrapper? hashRes = await _redisFactory.HashGetAllAsync(key).ConfigureAwait(false);
            if (hashRes is not { Status: true } || hashRes.Parent is not { Length: > 0 })
                return [];

            var active = new List<ActiveAccountSessionEntry>(hashRes.Parent.Length);
            var expiredFields = new List<string>();

            foreach (HashEntry entry in hashRes.Parent)
            {
                string field = entry.Name.ToString();
                string raw = entry.Value.HasValue ? entry.Value.ToString() : string.Empty;
                if (string.IsNullOrWhiteSpace(raw) ||
                    !JsonMode.TryFromJson<ActiveAccountSessionEntry>(raw, out var parsed) ||
                    parsed == null ||
                    NormalizeUtc(parsed.ExpiresUtc) <= nowUtc)
                {
                    if (!string.IsNullOrWhiteSpace(field))
                        expiredFields.Add(field);
                    continue;
                }

                active.Add(parsed with { ExpiresUtc = NormalizeUtc(parsed.ExpiresUtc) });
            }

            if (expiredFields.Count > 0)
            {
                await _redisFactory.HashDeleteAsync(key, expiredFields.ToArray()).ConfigureAwait(false);
            }

            return active;
        }
        catch
        {
            return [];
        }
    }

    public async Task RemoveActiveSessionAsync(string accountId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(sessionId))
            return;

        string normalizedAccountId = accountId.Trim();
        string normalizedSessionId = sessionId.Trim();

        if (_redisFactory == null)
        {
            if (_noRedisStore.ActiveSessions.TryGetValue(normalizedAccountId, out var map))
                map.TryRemove(normalizedSessionId, out _);
            return;
        }

        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            await _redisFactory.HashDeleteAsync(key, normalizedSessionId).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient Redis failure.
        }
    }

    public async Task ClearActiveSessionsAsync(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return;

        string normalizedAccountId = accountId.Trim();
        if (_redisFactory == null)
        {
            _noRedisStore.ActiveSessions.TryRemove(normalizedAccountId, out _);
            return;
        }

        try
        {
            string key = $"{AccountCachingCode.ActiveSessionsPrefix}{normalizedAccountId}";
            await _redisFactory.DeleteManyAsBaseResult(key).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient Redis failure.
        }
    }

    public async Task<bool> IsSnapshotHydratedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_redisFactory == null)
            return true;

        try
        {
            RedisValueWrapper? res = await _redisFactory
                .Get(AccountCachingCode.EdgeAuthSnapshotHydratedKey)
                .ConfigureAwait(false);
            return res is { Status: true } && string.Equals(res.As<string>(), "1", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> IsRedisReachableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_redisFactory == null)
            return false;

        try
        {
            RedisValueWrapper? res = await _redisFactory
                .Get(AccountCachingCode.EdgeAuthSnapshotHydratedKey)
                .ConfigureAwait(false);
            return res != null && (res.Status || IsRedisNullResult(res));
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> BackfillEdgeAuthSnapshotAsync(
        IReadOnlyList<string> disabledAccountIds,
        IReadOnlyList<EdgeAuthPermissionOverrideRModel> overrides,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_redisFactory == null)
        {
            foreach (string id in disabledAccountIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    _noRedisStore.DisabledAccounts[id.Trim()] = 1;
            }

            foreach (EdgeAuthPermissionOverrideRModel ovr in overrides)
            {
                if (!string.IsNullOrWhiteSpace(ovr.AccountId))
                    _noRedisStore.PermissionOverrides[ovr.AccountId.Trim()] = ovr;
            }

            return true;
        }

        try
        {
            await GetPermissionCatalogVersion().ConfigureAwait(false);

            string[] normalizedDisabled = disabledAccountIds
                .Where(static x => !string.IsNullOrWhiteSpace(x))
                .Select(static x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (normalizedDisabled.Length > 0)
            {
                await _redisFactory
                    .SetAddAsync(AccountCachingCode.DisabledSetKey, normalizedDisabled)
                    .ConfigureAwait(false);
            }

            if (overrides.Count > 0)
            {
                var hashEntries = new List<HashEntry>(overrides.Count);
                foreach (EdgeAuthPermissionOverrideRModel item in overrides)
                {
                    if (string.IsNullOrWhiteSpace(item.AccountId))
                        continue;

                    hashEntries.Add(new HashEntry(item.AccountId.Trim(), JsonMode.ToJson(item)));
                }

                if (hashEntries.Count > 0)
                {
                    await _redisFactory
                        .HashSetAsync(AccountCachingCode.PermissionOverridesHashKey, hashEntries.ToArray())
                        .ConfigureAwait(false);
                }
            }

            INpOnWrapperResult? sentinelRes = await _redisFactory
                .SetAsBaseResult(AccountCachingCode.EdgeAuthSnapshotHydratedKey, "1", PersistentMetaTtl)
                .ConfigureAwait(false);

            return sentinelRes?.Status ?? false;
        }
        catch
        {
            return false;
        }
    }

    public async Task<long> NextSnapshotSequenceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_redisFactory == null)
            return Interlocked.Increment(ref _noRedisStore.SnapshotSequence);

        try
        {
            RedisValueWrapper? res = await _redisFactory
                .StringIncrementAsync(AccountCachingCode.EdgeAuthSnapshotSequenceKey, 1L, PersistentMetaTtl)
                .ConfigureAwait(false);
            if (res is { Status: true } && res.As<long>() is long seq && seq > 0)
                return seq;
        }
        catch
        {
            // Fall back to monotonic timestamp sequence on transient Redis outage.
        }

        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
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

    public async Task<IDisposable?> TryAcquireDistributedLockAsync(
        string lockKey,
        TimeSpan ttl,
        TimeSpan? waitTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockKey);
        cancellationToken.ThrowIfCancellationRequested();

        if (_redisFactory == null)
            return NoOpLockReleaser.Instance;

        string ownerToken = Guid.NewGuid().ToString("N");
        DateTime deadlineUtc = DateTime.UtcNow + (waitTimeout ?? TimeSpan.FromSeconds(5));

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                RedisValueWrapper? res = await _redisFactory
                    .SetIfNotExistsAsync(lockKey, ownerToken, ttl)
                    .ConfigureAwait(false);

                if (res == null)
                    return NoOpLockReleaser.Instance;

                if (res.Status && res.As<bool>())
                    return new RedisLockReleaser(_redisFactory, lockKey, ownerToken);

                // If Redis is unreachable (Connection error), allow fallback to Postgres advisory lock.
                if (!res.Status && !IsRedisNullResult(res))
                    return NoOpLockReleaser.Instance;
            }
            catch
            {
                return NoOpLockReleaser.Instance;
            }

            if (DateTime.UtcNow >= deadlineUtc)
                return null;

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class NoOpLockReleaser : IDisposable
    {
        public static readonly NoOpLockReleaser Instance = new();
        public void Dispose() { }
    }

    private sealed class RedisLockReleaser(
        IRedisFactoryWrapper redisFactory,
        string lockKey,
        string ownerToken) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                RedisValueWrapper? current = redisFactory.Get(lockKey).GetAwaiter().GetResult();
                if (current is { Status: true } &&
                    string.Equals(current.As<string>(), ownerToken, StringComparison.Ordinal))
                {
                    redisFactory.DeleteAsBaseResult(lockKey).GetAwaiter().GetResult();
                }
            }
            catch
            {
                // Lock has bounded TTL and will expire automatically if Redis is transiently unreachable.
            }
        }
    }

    public async Task<EdgeAuthSnapshotRModel> BuildEdgeAuthSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DateTime snapshotStartedUtc = DateTime.UtcNow;
        DateTime nowUtc = snapshotStartedUtc;
        long catalogVersion = await GetPermissionCatalogVersion().ConfigureAwait(false);
        long snapshotSequence = await NextSnapshotSequenceAsync(cancellationToken).ConfigureAwait(false);

        if (_redisFactory == null)
        {
            return BuildInMemorySnapshot(snapshotStartedUtc, catalogVersion, snapshotSequence);
        }

        long nowUnixSec = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var activeRevocations = new List<EdgeAuthRevokedTokenRModel>();
        var disabledIds = new List<string>();
        var overridesByAccount = new Dictionary<string, EdgeAuthPermissionOverrideRModel>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await _redisFactory
                .SortedSetRemoveRangeByScoreAsync(
                    AccountCachingCode.RevokedZSetKey,
                    double.NegativeInfinity,
                    nowUnixSec,
                    Exclude.None)
                .ConfigureAwait(false);

            RedisValueWrapper? zMembersRes = await _redisFactory
                .SortedSetRangeByScoreAsync(
                    AccountCachingCode.RevokedZSetKey,
                    nowUnixSec,
                    double.PositiveInfinity,
                    Exclude.Start)
                .ConfigureAwait(false);

            RedisHashWrapper? expiriesRes = await _redisFactory
                .HashGetAllAsync(AccountCachingCode.RevokedExpiriesHashKey)
                .ConfigureAwait(false);

            var expiryMap = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var expiredExpiryFields = new List<string>();
            if (expiriesRes is { Status: true } && expiriesRes.Parent is { Length: > 0 })
            {
                foreach (HashEntry entry in expiriesRes.Parent)
                {
                    string key = entry.Name.ToString();
                    if (string.IsNullOrWhiteSpace(key))
                        continue;

                    if (long.TryParse(entry.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long expSec))
                    {
                        if (expSec > nowUnixSec)
                            expiryMap[key] = DateTimeOffset.FromUnixTimeSeconds(expSec).UtcDateTime;
                        else
                            expiredExpiryFields.Add(key);
                    }
                }
            }

            if (expiredExpiryFields.Count > 0)
            {
                await _redisFactory
                    .HashDeleteAsync(AccountCachingCode.RevokedExpiriesHashKey, expiredExpiryFields.ToArray())
                    .ConfigureAwait(false);
            }

            string?[]? revokedIds = zMembersRes is { Status: true } ? zMembersRes.AsArray<string>() : null;
            if (revokedIds is { Length: > 0 })
            {
                foreach (string? id in revokedIds)
                {
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    DateTime expiry = expiryMap.TryGetValue(id, out DateTime foundExpiry)
                        ? foundExpiry
                        : nowUtc.AddMinutes(_expirePermissionCacheMinutes);

                    if (expiry > nowUtc)
                    {
                        activeRevocations.Add(new EdgeAuthRevokedTokenRModel
                        {
                            SessionOrJwtId = id,
                            ExpiresUtc = expiry
                        });
                    }
                }
            }

            RedisValueWrapper? disabledRes = await _redisFactory
                .SetMembersAsync(AccountCachingCode.DisabledSetKey)
                .ConfigureAwait(false);
            string?[]? rawDisabled = disabledRes is { Status: true } ? disabledRes.AsArray<string>() : null;
            if (rawDisabled is { Length: > 0 })
            {
                foreach (string? id in rawDisabled)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                        disabledIds.Add(id.Trim());
                }
            }

            RedisHashWrapper? ovrRes = await _redisFactory
                .HashGetAllAsync(AccountCachingCode.PermissionOverridesHashKey)
                .ConfigureAwait(false);
            if (ovrRes is { Status: true } && ovrRes.Parent is { Length: > 0 })
            {
                foreach (HashEntry entry in ovrRes.Parent)
                {
                    string accountKey = entry.Name.ToString().Trim();
                    string rawJson = entry.Value.HasValue ? entry.Value.ToString() : string.Empty;
                    if (string.IsNullOrWhiteSpace(accountKey) || string.IsNullOrWhiteSpace(rawJson))
                        continue;

                    if (JsonMode.TryFromJson<EdgeAuthPermissionOverrideRModel>(rawJson, out var parsed) &&
                        parsed != null)
                    {
                        overridesByAccount[accountKey] = parsed with
                        {
                            AccountId = string.IsNullOrWhiteSpace(parsed.AccountId) ? accountKey : parsed.AccountId,
                            PermissionVersion = Math.Max(catalogVersion, parsed.PermissionVersion),
                            Overrides = parsed.Overrides is { Count: > 0 }
                                ? new Dictionary<string, bool>(parsed.Overrides, StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                        };
                    }
                }
            }

            RedisHashWrapper? versionsRes = await _redisFactory
                .HashGetAllAsync(AccountCachingCode.AccountPermissionVersionsHashKey)
                .ConfigureAwait(false);
            if (versionsRes is { Status: true } && versionsRes.Parent is { Length: > 0 })
            {
                foreach (HashEntry entry in versionsRes.Parent)
                {
                    string accountKey = entry.Name.ToString().Trim();
                    if (string.IsNullOrWhiteSpace(accountKey))
                        continue;

                    if (!long.TryParse(entry.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long accountVer) ||
                        accountVer <= 0)
                    {
                        continue;
                    }

                    long effectiveVer = Math.Max(catalogVersion, accountVer);
                    if (overridesByAccount.TryGetValue(accountKey, out EdgeAuthPermissionOverrideRModel? existing))
                    {
                        if (effectiveVer > existing.PermissionVersion)
                        {
                            overridesByAccount[accountKey] = existing with { PermissionVersion = effectiveVer };
                        }
                    }
                    else
                    {
                        overridesByAccount[accountKey] = new EdgeAuthPermissionOverrideRModel
                        {
                            AccountId = accountKey,
                            PermissionVersion = effectiveVer,
                            Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                        };
                    }
                }
            }
        }
        catch
        {
            // Return best-effort state collected so far.
        }

        return new EdgeAuthSnapshotRModel
        {
            RevokedTokens = activeRevocations,
            DisabledAccountIds = disabledIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            CatalogVersion = catalogVersion,
            PermissionOverrides = overridesByAccount.Values.ToList(),
            GeneratedUtc = snapshotStartedUtc,
            SnapshotSequence = snapshotSequence
        };
    }

    private EdgeAuthSnapshotRModel BuildInMemorySnapshot(DateTime snapshotStartedUtc, long catalogVersion, long snapshotSequence)
    {
        DateTime nowUtc = DateTime.UtcNow;
        var activeRevocations = new List<EdgeAuthRevokedTokenRModel>();
        foreach (KeyValuePair<string, DateTime> kvp in _noRedisStore.RevokedTokens)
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
                _noRedisStore.RevokedTokens.TryRemove(kvp.Key, out _);
            }
        }

        var overridesByAccount = new Dictionary<string, EdgeAuthPermissionOverrideRModel>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, EdgeAuthPermissionOverrideRModel> kvp in _noRedisStore.PermissionOverrides)
        {
            overridesByAccount[kvp.Key] = kvp.Value with
            {
                PermissionVersion = Math.Max(catalogVersion, kvp.Value.PermissionVersion)
            };
        }

        foreach (KeyValuePair<string, long> kvp in _noRedisStore.AccountVersions)
        {
            long effectiveVer = Math.Max(catalogVersion, kvp.Value);
            if (overridesByAccount.TryGetValue(kvp.Key, out var existing))
            {
                if (effectiveVer > existing.PermissionVersion)
                    overridesByAccount[kvp.Key] = existing with { PermissionVersion = effectiveVer };
            }
            else
            {
                overridesByAccount[kvp.Key] = new EdgeAuthPermissionOverrideRModel
                {
                    AccountId = kvp.Key,
                    PermissionVersion = effectiveVer,
                    Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                };
            }
        }

        return new EdgeAuthSnapshotRModel
        {
            RevokedTokens = activeRevocations,
            DisabledAccountIds = _noRedisStore.DisabledAccounts.Keys.ToList(),
            CatalogVersion = catalogVersion,
            PermissionOverrides = overridesByAccount.Values.ToList(),
            GeneratedUtc = snapshotStartedUtc,
            SnapshotSequence = snapshotSequence
        };
    }

    private static EdgeAuthPermissionOverrideRModel ToOverrideSnapshot(
        string accountId,
        AccountPermissionExceptionCacheState state)
    {
        var overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (AccountPermissionExceptionCacheItem item in state.Exceptions)
        {
            if (!string.IsNullOrWhiteSpace(item.ControllerCode))
            {
                overrides[item.ControllerCode] = item.AccessPermission == EPermissionAccessController.Enable;
            }
        }

        return new EdgeAuthPermissionOverrideRModel
        {
            AccountId = accountId,
            PermissionVersion = Math.Max(state.CatalogVersion, state.PermissionVersion),
            Overrides = overrides
        };
    }

    private void UpdateLastKnownCatalogVersion(long candidate)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _lastKnownCatalogVersion);
            if (candidate <= current)
                break;
        } while (Interlocked.CompareExchange(ref _lastKnownCatalogVersion, candidate, current) != current);
    }

    private static bool IsRedisNullResult(INpOnWrapperResult? res) =>
        res is { Status: false } &&
        (string.Equals(res.ErrorMessage, EDbError.RedisValueIsNull.GetDisplayName(), StringComparison.OrdinalIgnoreCase) ||
         string.Equals(res.ErrorMessage, EDbError.RedisValueIsNull.ToString(), StringComparison.OrdinalIgnoreCase) ||
         (res.ErrorMessage?.Contains("RedisValueIsNull", StringComparison.OrdinalIgnoreCase) ?? false));

    private static DateTime NormalizeUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            _ => value.ToUniversalTime()
        };
    }

    private sealed class InMemoryNoRedisStore
    {
        public ConcurrentDictionary<string, AccountPermissionExceptionCacheState> PermissionStates { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, EdgeAuthPermissionOverrideRModel> PermissionOverrides { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, long> AccountVersions { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, byte> DisabledAccounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> RevokedTokens { get; } =
            new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, ConcurrentDictionary<string, ActiveAccountSessionEntry>> ActiveSessions { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public long CatalogVersion = 1;
        public long SnapshotSequence;
    }
}
