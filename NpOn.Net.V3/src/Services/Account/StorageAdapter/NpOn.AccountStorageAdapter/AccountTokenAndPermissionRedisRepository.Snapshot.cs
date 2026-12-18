using System.Globalization;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.NpOn.RedisExtCm.Results;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using StackExchange.Redis;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public sealed partial class AccountTokenAndPermissionRedisRepository
{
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

    private EdgeAuthSnapshotRModel BuildInMemorySnapshot(
        DateTime snapshotStartedUtc,
        long catalogVersion,
        long snapshotSequence)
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
}
