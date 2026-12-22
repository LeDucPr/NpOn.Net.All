using System.Collections.Concurrent;
using System.Globalization;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using StackExchange.Redis;
using NpOn.Data.Redis.Results;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public sealed partial class AccountTokenAndPermissionRedisRepository
{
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
            // Fail-closed: never treat a session as valid when revocation store lookup fails.
            return true;
        }
    }

    private const string PrefixRefreshClaim = "npon:acc:rt:claimed:";
    private const string PrefixLoginFailCount = "npon:acc:login:fail:";
    private const string PrefixLoginLockout = "npon:acc:login:lock:";

    public async Task<bool> TryClaimRefreshTokenRotationAsync(string refreshToken, DateTime expiresUtc)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return false;

        string normalized = refreshToken.Trim();
        DateTime nowUtc = DateTime.UtcNow;
        DateTime effectiveExpiry = NormalizeUtc(expiresUtc);
        if (effectiveExpiry <= nowUtc)
            effectiveExpiry = nowUtc.AddMinutes(5);

        if (_redisFactory == null)
        {
            if (_noRedisStore.ConsumedRefreshTokens.TryGetValue(normalized, out DateTime existingExp) && existingExp <= nowUtc)
                _noRedisStore.ConsumedRefreshTokens.TryRemove(normalized, out _);

            return _noRedisStore.ConsumedRefreshTokens.TryAdd(normalized, effectiveExpiry);
        }

        try
        {
            TimeSpan ttl = effectiveExpiry - nowUtc;
            string claimKey = $"{PrefixRefreshClaim}{normalized}";
            RedisValueWrapper? res = await _redisFactory
                .StringIncrementAsync(claimKey, 1, ttl)
                .ConfigureAwait(false);
            if (res is { Status: true })
            {
                long? value = res.As<long?>();
                return value == 1L;
            }

            return false;
        }
        catch
        {
            // Fail-closed on Redis outage during atomic single-use refresh token claim.
            return false;
        }
    }

    public async Task<bool> IsAccountLockedOutAsync(string accountKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey))
            return false;

        string normalized = accountKey.Trim().ToLowerInvariant();
        DateTime nowUtc = DateTime.UtcNow;

        if (_redisFactory == null)
        {
            if (_noRedisStore.LockedOutAccounts.TryGetValue(normalized, out DateTime lockoutUntil))
            {
                if (lockoutUntil > nowUtc)
                    return true;
                _noRedisStore.LockedOutAccounts.TryRemove(normalized, out _);
            }
            return false;
        }

        try
        {
            string lockKey = $"{PrefixLoginLockout}{normalized}";
            RedisValueWrapper? res = await _redisFactory.Get(lockKey).ConfigureAwait(false);
            if (res is { Status: true })
            {
                string? raw = res.As<string>();
                if (!string.IsNullOrWhiteSpace(raw) &&
                    long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lockUntilSec))
                {
                    return lockUntilSec > new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds();
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> RecordFailedLoginAttemptAsync(
        string accountKey,
        int maxAttempts = 5,
        int windowMinutes = 15,
        int lockoutMinutes = 15)
    {
        if (string.IsNullOrWhiteSpace(accountKey))
            return false;

        string normalized = accountKey.Trim().ToLowerInvariant();
        int effectiveMax = Math.Max(1, maxAttempts);
        TimeSpan windowTtl = TimeSpan.FromMinutes(Math.Max(1, windowMinutes));
        TimeSpan lockoutTtl = TimeSpan.FromMinutes(Math.Max(1, lockoutMinutes));
        DateTime nowUtc = DateTime.UtcNow;

        if (_redisFactory == null)
        {
            var updated = _noRedisStore.FailedLoginAttempts.AddOrUpdate(
                normalized,
                _ => (1, nowUtc.Add(windowTtl)),
                (_, prev) => prev.WindowExpiryUtc <= nowUtc
                    ? (1, nowUtc.Add(windowTtl))
                    : (prev.Count + 1, prev.WindowExpiryUtc));

            if (updated.Count >= effectiveMax)
            {
                _noRedisStore.LockedOutAccounts[normalized] = nowUtc.Add(lockoutTtl);
                return true;
            }
            return false;
        }

        try
        {
            string failKey = $"{PrefixLoginFailCount}{normalized}";
            RedisValueWrapper? incRes = await _redisFactory
                .StringIncrementAsync(failKey, 1, windowTtl)
                .ConfigureAwait(false);
            long count = incRes is { Status: true } ? incRes.As<long>() : 0;
            if (count >= effectiveMax)
            {
                long lockUntilSec = new DateTimeOffset(nowUtc.Add(lockoutTtl), TimeSpan.Zero).ToUnixTimeSeconds();
                await _redisFactory
                    .SetAsBaseResult($"{PrefixLoginLockout}{normalized}", lockUntilSec.ToString(CultureInfo.InvariantCulture), lockoutTtl)
                    .ConfigureAwait(false);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public async Task ClearFailedLoginAttemptsAsync(string accountKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey))
            return;

        string normalized = accountKey.Trim().ToLowerInvariant();
        if (_redisFactory == null)
        {
            _noRedisStore.FailedLoginAttempts.TryRemove(normalized, out _);
            _noRedisStore.LockedOutAccounts.TryRemove(normalized, out _);
            return;
        }

        try
        {
            await _redisFactory
                .DeleteManyAsBaseResult($"{PrefixLoginFailCount}{normalized}", $"{PrefixLoginLockout}{normalized}")
                .ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient Redis error on lockout reset.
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
}
