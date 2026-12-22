using System.Collections.Concurrent;
using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.Jwt.Services;

/// <summary>
/// Thread-safe L1 revocation and disabled-account store using immutable <see cref="FrozenDictionary{TKey,TValue}"/> /
/// <see cref="FrozenSet{T}"/> snapshots swapped atomically via <see cref="Interlocked.Exchange{T}"/>,
/// watermark protection against out-of-order snapshots, and fail-closed capacity tracking without silent truncation.
/// </summary>
public sealed class InMemoryTokenRevocationCache : ITokenRevocationCache
{
    private sealed record RevocationSnapshotState(
        FrozenDictionary<string, DateTimeOffset> RevokedTokens,
        FrozenSet<string> DisabledAccounts,
        DateTimeOffset SnapshotWatermarkUtc,
        long SnapshotSequence);

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expiry, DateTimeOffset OccurredUtc)> _pushRevoked =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, (bool IsDisabled, DateTimeOffset OccurredUtc)> _pushDisabled =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _applyLock = new();
    private readonly int _maxEntries;
    private readonly long _hardCeiling;
    private readonly ILogger<InMemoryTokenRevocationCache> _logger;

    private RevocationSnapshotState _snapshotState = new(
        FrozenDictionary<string, DateTimeOffset>.Empty,
        FrozenSet<string>.Empty,
        DateTimeOffset.MinValue,
        0);

    private volatile bool _isHydrated;
    private volatile bool _isCapacityExceeded;
    private int _capacityWarningLogged;
    private long _lastSyncedUtcTicks;

    public InMemoryTokenRevocationCache()
        : this(options: null, logger: null)
    {
    }

    public InMemoryTokenRevocationCache(IOptions<EdgeSecurityOptions>? options)
        : this(options, logger: null)
    {
    }

    public InMemoryTokenRevocationCache(
        IOptions<EdgeSecurityOptions>? options,
        ILogger<InMemoryTokenRevocationCache>? logger = null)
    {
        int configuredMax = options?.Value.MaxRevokedEntries ?? 100_000;
        _maxEntries = configuredMax > 0 ? configuredMax : 100_000;
        _hardCeiling = (long)_maxEntries * 2;
        _logger = logger ?? NullLogger<InMemoryTokenRevocationCache>.Instance;
    }

    public bool IsHydrated => _isHydrated;
    public bool IsCapacityExceeded => _isCapacityExceeded;

    public DateTimeOffset? LastSyncedUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastSyncedUtcTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }

    public ValueTask<bool> IsRevokedAsync(string sessionOrJwtId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sessionOrJwtId))
            return ValueTask.FromResult(true);

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        if (_pushRevoked.TryGetValue(sessionOrJwtId, out (DateTimeOffset Expiry, DateTimeOffset OccurredUtc) pushEntry))
        {
            if (pushEntry.Expiry > nowUtc)
                return ValueTask.FromResult(true);

            _pushRevoked.TryRemove(KeyValuePair.Create(sessionOrJwtId, pushEntry));
        }

        RevocationSnapshotState snapshot = Volatile.Read(ref _snapshotState);
        if (snapshot.RevokedTokens.TryGetValue(sessionOrJwtId, out DateTimeOffset snapExpiry))
        {
            return ValueTask.FromResult(snapExpiry > nowUtc);
        }

        return ValueTask.FromResult(false);
    }

    public ValueTask<bool> IsAccountDisabledAsync(string accountId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(accountId))
            return ValueTask.FromResult(true);

        string normalized = accountId.Trim();
        RevocationSnapshotState snapshot = Volatile.Read(ref _snapshotState);

        if (_pushDisabled.TryGetValue(normalized, out (bool IsDisabled, DateTimeOffset OccurredUtc) pushEntry) &&
            pushEntry.OccurredUtc >= snapshot.SnapshotWatermarkUtc)
        {
            return ValueTask.FromResult(pushEntry.IsDisabled);
        }

        return ValueTask.FromResult(snapshot.DisabledAccounts.Contains(normalized));
    }

    public ValueTask MarkRevokedAsync(
        string sessionOrJwtId,
        DateTimeOffset expiresUtc,
        CancellationToken cancellationToken = default)
        => MarkRevokedAsync(sessionOrJwtId, expiresUtc, DateTimeOffset.UtcNow, cancellationToken);

    public ValueTask MarkRevokedAsync(
        string sessionOrJwtId,
        DateTimeOffset expiresUtc,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sessionOrJwtId))
            return ValueTask.CompletedTask;

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        if (expiresUtc <= nowUtc)
            return ValueTask.CompletedTask;

        DateTimeOffset effectiveOccurred = EnsureUtc(occurredUtc);

        _pushRevoked.AddOrUpdate(
            sessionOrJwtId,
            _ => (expiresUtc, effectiveOccurred),
            (_, existing) => effectiveOccurred < existing.OccurredUtc
                ? existing
                : (expiresUtc > existing.Expiry ? expiresUtc : existing.Expiry, effectiveOccurred));

        PruneExpiredAndEvaluateCapacity(nowUtc);
        return ValueTask.CompletedTask;
    }

    public ValueTask MarkAccountDisabledAsync(
        string accountId,
        bool isDisabled,
        CancellationToken cancellationToken = default)
        => MarkAccountDisabledAsync(accountId, isDisabled, DateTimeOffset.UtcNow, cancellationToken);

    public ValueTask MarkAccountDisabledAsync(
        string accountId,
        bool isDisabled,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(accountId))
        {
            string normalized = accountId.Trim();
            DateTimeOffset effectiveOccurred = EnsureUtc(occurredUtc);
            _pushDisabled.AddOrUpdate(
                normalized,
                _ => (isDisabled, effectiveOccurred),
                (_, existing) => effectiveOccurred < existing.OccurredUtc
                    ? existing
                    : (isDisabled, effectiveOccurred));
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ApplySnapshotAsync(EdgeAuthSnapshotModel snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        DateTimeOffset snapshotWatermarkUtc = EnsureUtc(snapshot.GeneratedUtc);

        lock (_applyLock)
        {
            RevocationSnapshotState current = Volatile.Read(ref _snapshotState);

            if (snapshot.SnapshotSequence > 0 && current.SnapshotSequence > 0)
            {
                if (snapshot.SnapshotSequence < current.SnapshotSequence)
                    return ValueTask.CompletedTask;
            }
            else if (snapshot.SnapshotSequence == 0 &&
                     current.SnapshotSequence == 0 &&
                     current.SnapshotWatermarkUtc != DateTimeOffset.MinValue &&
                     snapshotWatermarkUtc < current.SnapshotWatermarkUtc)
            {
                return ValueTask.CompletedTask;
            }

            var revokedDict = new Dictionary<string, DateTimeOffset>(
                snapshot.RevokedTokens.Count,
                StringComparer.Ordinal);

            foreach (RevokedTokenSnapshotItem item in snapshot.RevokedTokens)
            {
                if (string.IsNullOrWhiteSpace(item.SessionOrJwtId))
                    continue;

                DateTimeOffset expiryOffset = EnsureUtc(item.ExpiresUtc);
                if (expiryOffset > nowUtc)
                {
                    if (!revokedDict.TryGetValue(item.SessionOrJwtId, out DateTimeOffset existingExpiry) ||
                        expiryOffset > existingExpiry)
                    {
                        revokedDict[item.SessionOrJwtId] = expiryOffset;
                    }
                }
            }

            var revokedToPrune = new List<KeyValuePair<string, (DateTimeOffset Expiry, DateTimeOffset OccurredUtc)>>();
            foreach (KeyValuePair<string, (DateTimeOffset Expiry, DateTimeOffset OccurredUtc)> kvp in _pushRevoked)
            {
                if (kvp.Value.Expiry <= nowUtc || kvp.Value.OccurredUtc < snapshotWatermarkUtc)
                {
                    revokedToPrune.Add(kvp);
                    continue;
                }

                if (!revokedDict.TryGetValue(kvp.Key, out DateTimeOffset existingExpiry) ||
                    kvp.Value.Expiry > existingExpiry)
                {
                    revokedDict[kvp.Key] = kvp.Value.Expiry;
                }
                revokedToPrune.Add(kvp);
            }

            var disabledSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string accountId in snapshot.DisabledAccountIds)
            {
                if (!string.IsNullOrWhiteSpace(accountId))
                    disabledSet.Add(accountId.Trim());
            }

            var disabledToPrune = new List<KeyValuePair<string, (bool IsDisabled, DateTimeOffset OccurredUtc)>>();
            foreach (KeyValuePair<string, (bool IsDisabled, DateTimeOffset OccurredUtc)> kvp in _pushDisabled)
            {
                if (kvp.Value.OccurredUtc < snapshotWatermarkUtc)
                {
                    disabledToPrune.Add(kvp);
                    continue;
                }

                if (kvp.Value.IsDisabled)
                    disabledSet.Add(kvp.Key);
                else
                    disabledSet.Remove(kvp.Key);

                disabledToPrune.Add(kvp);
            }

            var nextState = new RevocationSnapshotState(
                revokedDict.ToFrozenDictionary(StringComparer.Ordinal),
                disabledSet.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
                snapshotWatermarkUtc,
                Math.Max(current.SnapshotSequence, snapshot.SnapshotSequence));

            Interlocked.Exchange(ref _snapshotState, nextState);
            Interlocked.Exchange(ref _lastSyncedUtcTicks, nowUtc.UtcTicks);
            _isHydrated = true;

            foreach (var kvp in revokedToPrune)
                _pushRevoked.TryRemove(kvp);
            foreach (var kvp in disabledToPrune)
                _pushDisabled.TryRemove(kvp);

            EvaluateCapacity(nextState.RevokedTokens.Count);
        }

        return ValueTask.CompletedTask;
    }

    private void PruneExpiredAndEvaluateCapacity(DateTimeOffset nowUtc)
    {
        RevocationSnapshotState snapshot = Volatile.Read(ref _snapshotState);
        long estimatedTotal = (long)snapshot.RevokedTokens.Count + _pushRevoked.Count;
        if (estimatedTotal <= _maxEntries && !_isCapacityExceeded)
            return;

        foreach (KeyValuePair<string, (DateTimeOffset Expiry, DateTimeOffset OccurredUtc)> kvp in _pushRevoked)
        {
            if (kvp.Value.Expiry <= nowUtc)
                _pushRevoked.TryRemove(kvp);
        }

        long activeCount = 0;
        foreach (KeyValuePair<string, DateTimeOffset> kvp in snapshot.RevokedTokens)
        {
            if (kvp.Value > nowUtc)
                activeCount++;
        }

        foreach (KeyValuePair<string, (DateTimeOffset Expiry, DateTimeOffset OccurredUtc)> kvp in _pushRevoked)
        {
            if (kvp.Value.Expiry > nowUtc && !snapshot.RevokedTokens.ContainsKey(kvp.Key))
                activeCount++;
        }

        EvaluateCapacity(activeCount);
    }

    private void EvaluateCapacity(long activeCount)
    {
        if (activeCount > _hardCeiling)
        {
            _isCapacityExceeded = true;
            if (Interlocked.Exchange(ref _capacityWarningLogged, 2) < 2)
            {
                _logger.LogCritical(
                    "Edge revocation cache hard ceiling exceeded ({ActiveCount} > {HardCeiling}). Failing closed with 503/Unavailable while retaining all active revocations.",
                    activeCount,
                    _hardCeiling);
            }
            return;
        }

        _isCapacityExceeded = false;

        if (activeCount > _maxEntries)
        {
            if (Interlocked.Exchange(ref _capacityWarningLogged, 1) == 0)
            {
                _logger.LogCritical(
                    "Edge revocation cache exceeded soft threshold ({ActiveCount} > {MaxEntries}). Retaining all active unexpired revocations up to hard ceiling {HardCeiling}.",
                    activeCount,
                    _maxEntries,
                    _hardCeiling);
            }
        }
        else
        {
            Interlocked.Exchange(ref _capacityWarningLogged, 0);
        }
    }

    private static DateTimeOffset EnsureUtc(DateTime value)
    {
        DateTime utc = value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private static DateTimeOffset EnsureUtc(DateTimeOffset value) => value.ToUniversalTime();
}

/// <summary>
/// Fail-closed in-memory edge permission evaluator combining JWT bitwise masks,
/// <c>perm_ver</c> freshness checks, immutable <see cref="FrozenDictionary{TKey,TValue}"/> cold-start snapshots,
/// and an O(1) lock-free <see cref="ConcurrentDictionary{TKey,TValue}"/> push overlay with watermark merge
/// (zero full-table rebuilds on push invalidations).
/// </summary>
public sealed class FailClosedEdgePermissionEvaluator : IEdgePermissionEvaluator
{
    private static readonly IReadOnlyDictionary<string, bool> EmptyOverrides =
        FrozenDictionary<string, bool>.Empty;

    private sealed class AccountPermissionState(
        long permissionVersion,
        DateTimeOffset lastUpdatedUtc,
        IReadOnlyDictionary<string, bool> overrides)
    {
        public long PermissionVersion { get; } = permissionVersion;
        public DateTimeOffset LastUpdatedUtc { get; } = lastUpdatedUtc;
        public IReadOnlyDictionary<string, bool> Overrides { get; } = overrides;
    }

    private sealed record PermissionSnapshotState(
        FrozenDictionary<string, AccountPermissionState> AccountStates,
        DateTimeOffset SnapshotWatermarkUtc,
        long SnapshotSequence);

    private readonly ConcurrentDictionary<string, AccountPermissionState> _pushStates =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _snapshotApplyLock = new();

    private PermissionSnapshotState _snapshotState = new(
        FrozenDictionary<string, AccountPermissionState>.Empty,
        DateTimeOffset.MinValue,
        0);

    private long _catalogVersion;

    public long CatalogVersion => Interlocked.Read(ref _catalogVersion);

    public ValueTask<bool> IsPermissionVersionStaleAsync(
        string accountId,
        long tokenPermissionVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (tokenPermissionVersion < 0)
            return ValueTask.FromResult(true);

        long catalogVer = Interlocked.Read(ref _catalogVersion);
        if (catalogVer > 0 && tokenPermissionVersion < catalogVer)
            return ValueTask.FromResult(true);

        if (!string.IsNullOrWhiteSpace(accountId) &&
            TryGetEffectiveState(accountId.Trim(), out AccountPermissionState? state) &&
            state is not null &&
            state.PermissionVersion > 0 &&
            tokenPermissionVersion < state.PermissionVersion)
        {
            return ValueTask.FromResult(true);
        }

        return ValueTask.FromResult(false);
    }

    public ValueTask<bool> IsAuthorizedAsync(
        string accountId,
        long basePermissionMask,
        long requiredPermissionMask,
        string controllerCode,
        long tokenPermissionVersion,
        CancellationToken cancellationToken = default)
        => IsAuthorizedAsync(
            accountId,
            basePermissionMask,
            requiredPermissionMask,
            actionPermissionMask: 0,
            controllerCode,
            tokenPermissionVersion,
            cancellationToken);

    public ValueTask<bool> IsAuthorizedAsync(
        string accountId,
        long basePermissionMask,
        long controllerPermissionMask,
        long actionPermissionMask,
        string controllerCode,
        long tokenPermissionVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(accountId) ||
            string.IsNullOrWhiteSpace(controllerCode) ||
            tokenPermissionVersion < 0)
        {
            return ValueTask.FromResult(false);
        }

        long catalogVer = Interlocked.Read(ref _catalogVersion);
        if (catalogVer > 0 && tokenPermissionVersion < catalogVer)
            return ValueTask.FromResult(false);

        if (TryGetEffectiveState(accountId.Trim(), out AccountPermissionState? state) &&
            state is not null)
        {
            if (state.PermissionVersion > 0 && tokenPermissionVersion < state.PermissionVersion)
                return ValueTask.FromResult(false);

            if (state.Overrides.TryGetValue(controllerCode, out bool explicitAllow))
                return ValueTask.FromResult(explicitAllow);
        }

        if (basePermissionMask == 0 || (controllerPermissionMask == 0 && actionPermissionMask == 0))
            return ValueTask.FromResult(false);

        if (controllerPermissionMask != 0 && (basePermissionMask & controllerPermissionMask) == 0)
            return ValueTask.FromResult(false);

        if (actionPermissionMask != 0 && (basePermissionMask & actionPermissionMask) == 0)
            return ValueTask.FromResult(false);

        return ValueTask.FromResult(true);
    }

    public ValueTask ApplyPermissionSnapshotAsync(
        EdgeAuthSnapshotModel snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset snapshotUtc = EnsureUtc(snapshot.GeneratedUtc);

        lock (_snapshotApplyLock)
        {
            PermissionSnapshotState current = Volatile.Read(ref _snapshotState);

            if (snapshot.SnapshotSequence > 0 && current.SnapshotSequence > 0)
            {
                if (snapshot.SnapshotSequence < current.SnapshotSequence)
                    return ValueTask.CompletedTask;
            }
            else if (snapshot.SnapshotSequence == 0 &&
                     current.SnapshotSequence == 0 &&
                     current.SnapshotWatermarkUtc != DateTimeOffset.MinValue &&
                     snapshotUtc < current.SnapshotWatermarkUtc)
            {
                return ValueTask.CompletedTask;
            }

            if (snapshot.CatalogVersion > 0)
            {
                BumpCatalogVersionInternal(snapshot.CatalogVersion);
            }

            var nextStates = new Dictionary<string, AccountPermissionState>(
                Math.Max(snapshot.PermissionOverrides.Count, current.AccountStates.Count),
                StringComparer.OrdinalIgnoreCase);

            foreach (AccountPermissionSnapshotItem item in snapshot.PermissionOverrides)
            {
                if (string.IsNullOrWhiteSpace(item.AccountId))
                    continue;

                IReadOnlyDictionary<string, bool> overrides = item.Overrides is { Count: > 0 }
                    ? item.Overrides.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
                    : EmptyOverrides;

                nextStates[item.AccountId.Trim()] = new AccountPermissionState(
                    item.PermissionVersion,
                    snapshotUtc,
                    overrides);
            }

            long effectiveCatalogVersion = Interlocked.Read(ref _catalogVersion);

            foreach (KeyValuePair<string, AccountPermissionState> kvp in current.AccountStates)
            {
                MergeSurvivingState(nextStates, kvp.Key, kvp.Value, snapshotUtc, effectiveCatalogVersion);
            }

            var pushToPrune = new List<KeyValuePair<string, AccountPermissionState>>();
            foreach (KeyValuePair<string, AccountPermissionState> kvp in _pushStates)
            {
                MergeSurvivingState(nextStates, kvp.Key, kvp.Value, snapshotUtc, effectiveCatalogVersion);
                pushToPrune.Add(kvp);
            }

            var nextSnapshot = new PermissionSnapshotState(
                nextStates.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                snapshotUtc,
                Math.Max(current.SnapshotSequence, snapshot.SnapshotSequence));

            // Publish merged snapshot BEFORE pruning push overlay so concurrent readers never observe a visibility gap.
            Interlocked.Exchange(ref _snapshotState, nextSnapshot);

            foreach (KeyValuePair<string, AccountPermissionState> kvp in pushToPrune)
            {
                _pushStates.TryRemove(kvp);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InvalidateAccountAsync(
        string accountId,
        long? newPermissionVersion = null,
        IReadOnlyDictionary<string, bool>? overrides = null,
        CancellationToken cancellationToken = default)
        => InvalidateAccountAsync(
            accountId,
            newPermissionVersion,
            overrides,
            occurredUtc: null,
            isFullAccountOverrideMap: false,
            cancellationToken);

    public ValueTask InvalidateAccountAsync(
        string accountId,
        long? newPermissionVersion,
        IReadOnlyDictionary<string, bool>? overrides,
        DateTime? occurredUtc,
        bool isFullAccountOverrideMap,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(accountId))
            return ValueTask.CompletedTask;

        string normalized = accountId.Trim();
        DateTimeOffset effectiveOccurredUtc = occurredUtc.HasValue
            ? EnsureUtc(occurredUtc.Value)
            : DateTimeOffset.UtcNow;

        while (true)
        {
            PermissionSnapshotState snapshot = Volatile.Read(ref _snapshotState);
            snapshot.AccountStates.TryGetValue(normalized, out AccountPermissionState? snapState);
            bool hadPush = _pushStates.TryGetValue(normalized, out AccountPermissionState? currentPush);

            AccountPermissionState? existing = hadPush && snapState is not null
                ? SelectNewerState(currentPush!, snapState)
                : hadPush
                    ? currentPush
                    : snapState;

            if (existing is not null && newPermissionVersion.HasValue)
            {
                if (newPermissionVersion.Value < existing.PermissionVersion)
                    return ValueTask.CompletedTask;

                if (newPermissionVersion.Value == existing.PermissionVersion &&
                    effectiveOccurredUtc < existing.LastUpdatedUtc)
                {
                    return ValueTask.CompletedTask;
                }
            }

            long nextVer = newPermissionVersion ?? (existing is not null ? existing.PermissionVersion + 1 : 1);
            IReadOnlyDictionary<string, bool> nextOverrides = BuildNextOverrides(
                existing?.Overrides,
                overrides,
                isFullAccountOverrideMap);

            var updated = new AccountPermissionState(nextVer, effectiveOccurredUtc, nextOverrides);

            if (hadPush)
            {
                if (_pushStates.TryUpdate(normalized, updated, currentPush!))
                    return ValueTask.CompletedTask;
            }
            else
            {
                if (_pushStates.TryAdd(normalized, updated))
                    return ValueTask.CompletedTask;
            }
        }
    }

    public ValueTask BumpCatalogVersionAsync(long catalogVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (catalogVersion > 0)
            BumpCatalogVersionInternal(catalogVersion);

        return ValueTask.CompletedTask;
    }

    private bool TryGetEffectiveState(string normalizedAccountId, out AccountPermissionState? state)
    {
        PermissionSnapshotState snapshot = Volatile.Read(ref _snapshotState);
        bool hasPush = _pushStates.TryGetValue(normalizedAccountId, out AccountPermissionState? pushState);
        bool hasSnap = snapshot.AccountStates.TryGetValue(normalizedAccountId, out AccountPermissionState? snapState);

        if (hasPush && hasSnap)
        {
            state = SelectNewerState(pushState!, snapState!);
            return true;
        }

        if (hasPush)
        {
            state = pushState;
            return true;
        }

        if (hasSnap)
        {
            state = snapState;
            return true;
        }

        state = null;
        return false;
    }

    private static AccountPermissionState SelectNewerState(
        AccountPermissionState first,
        AccountPermissionState second)
    {
        if (first.PermissionVersion > second.PermissionVersion)
            return first;
        if (first.PermissionVersion < second.PermissionVersion)
            return second;
        return first.LastUpdatedUtc >= second.LastUpdatedUtc ? first : second;
    }

    private static void MergeSurvivingState(
        Dictionary<string, AccountPermissionState> nextStates,
        string accountId,
        AccountPermissionState candidate,
        DateTimeOffset snapshotUtc,
        long effectiveCatalogVersion)
    {
        if (nextStates.TryGetValue(accountId, out AccountPermissionState? existingTarget))
        {
            if (candidate.PermissionVersion > existingTarget.PermissionVersion ||
                (candidate.PermissionVersion == existingTarget.PermissionVersion &&
                 candidate.LastUpdatedUtc > existingTarget.LastUpdatedUtc))
            {
                nextStates[accountId] = candidate;
            }
        }
        else if (candidate.LastUpdatedUtc > snapshotUtc ||
                 (candidate.PermissionVersion > 0 && candidate.PermissionVersion > effectiveCatalogVersion))
        {
            nextStates[accountId] = candidate;
        }
    }

    private static IReadOnlyDictionary<string, bool> BuildNextOverrides(
        IReadOnlyDictionary<string, bool>? existingOverrides,
        IReadOnlyDictionary<string, bool>? incomingOverrides,
        bool isFullAccountOverrideMap)
    {
        if (isFullAccountOverrideMap)
        {
            if (incomingOverrides is not { Count: > 0 })
                return EmptyOverrides;

            var copy = new Dictionary<string, bool>(incomingOverrides.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, bool> entry in incomingOverrides)
                copy[entry.Key] = entry.Value;
            return copy;
        }

        if (incomingOverrides is null)
            return existingOverrides ?? EmptyOverrides;

        if (existingOverrides is null || existingOverrides.Count == 0)
        {
            if (incomingOverrides.Count == 0)
                return EmptyOverrides;

            var copy = new Dictionary<string, bool>(incomingOverrides.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, bool> entry in incomingOverrides)
                copy[entry.Key] = entry.Value;
            return copy;
        }

        var merged = new Dictionary<string, bool>(
            existingOverrides.Count + incomingOverrides.Count,
            StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, bool> entry in existingOverrides)
            merged[entry.Key] = entry.Value;
        foreach (KeyValuePair<string, bool> entry in incomingOverrides)
            merged[entry.Key] = entry.Value;
        return merged;
    }

    private void BumpCatalogVersionInternal(long catalogVersion)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _catalogVersion);
            if (catalogVersion <= current)
                break;
        } while (Interlocked.CompareExchange(ref _catalogVersion, catalogVersion, current) != current);
    }

    private static DateTimeOffset EnsureUtc(DateTime value)
    {
        DateTime utc = value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }
}

/// <summary>
/// Default subscriber that routes push invalidation events to <see cref="ITokenRevocationCache"/> and <see cref="IEdgePermissionEvaluator"/>.
/// </summary>
public sealed class EdgeAuthInvalidationSubscriber(
    ITokenRevocationCache revocationCache,
    IEdgePermissionEvaluator permissionEvaluator) : IEdgeAuthInvalidationSubscriber
{
    public async ValueTask HandleInvalidationAsync(
        EdgeAuthInvalidationEvent invalidationEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invalidationEvent);

        DateTime utcOccurred = invalidationEvent.OccurredUtc.Kind == DateTimeKind.Utc
            ? invalidationEvent.OccurredUtc
            : DateTime.SpecifyKind(invalidationEvent.OccurredUtc, DateTimeKind.Utc);
        var occurredOffset = new DateTimeOffset(utcOccurred, TimeSpan.Zero);

        switch (invalidationEvent.EventType)
        {
            case EdgeAuthInvalidationType.SessionRevoked:
            {
                DateTimeOffset expiry = invalidationEvent.ExpiresUtc.HasValue
                    ? new DateTimeOffset(invalidationEvent.ExpiresUtc.Value.Kind == DateTimeKind.Utc
                        ? invalidationEvent.ExpiresUtc.Value
                        : DateTime.SpecifyKind(invalidationEvent.ExpiresUtc.Value, DateTimeKind.Utc))
                    : DateTimeOffset.UtcNow.AddHours(24);
                if (!string.IsNullOrWhiteSpace(invalidationEvent.SessionId))
                {
                    await revocationCache
                        .MarkRevokedAsync(invalidationEvent.SessionId, expiry, occurredOffset, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(invalidationEvent.JwtId))
                {
                    await revocationCache
                        .MarkRevokedAsync(invalidationEvent.JwtId, expiry, occurredOffset, cancellationToken)
                        .ConfigureAwait(false);
                }
                break;
            }
            case EdgeAuthInvalidationType.AccountDisabled:
            {
                if (!string.IsNullOrWhiteSpace(invalidationEvent.AccountId))
                {
                    await revocationCache.MarkAccountDisabledAsync(
                        invalidationEvent.AccountId,
                        invalidationEvent.IsDisabled ?? true,
                        occurredOffset,
                        cancellationToken).ConfigureAwait(false);
                }
                break;
            }
            case EdgeAuthInvalidationType.PermissionUpdated:
            {
                if (invalidationEvent.CatalogVersion.HasValue && string.IsNullOrWhiteSpace(invalidationEvent.AccountId))
                {
                    await permissionEvaluator.BumpCatalogVersionAsync(
                        invalidationEvent.CatalogVersion.Value,
                        cancellationToken).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(invalidationEvent.AccountId))
                {
                    await permissionEvaluator.InvalidateAccountAsync(
                        invalidationEvent.AccountId,
                        invalidationEvent.PermissionVersion,
                        invalidationEvent.PermissionOverrides,
                        utcOccurred,
                        invalidationEvent.IsFullAccountOverrideMap,
                        cancellationToken).ConfigureAwait(false);
                }
                break;
            }
            case EdgeAuthInvalidationType.CatalogBumped:
            {
                if (invalidationEvent.CatalogVersion.HasValue)
                {
                    await permissionEvaluator.BumpCatalogVersionAsync(
                        invalidationEvent.CatalogVersion.Value,
                        cancellationToken).ConfigureAwait(false);
                }
                break;
            }
        }
    }
}
