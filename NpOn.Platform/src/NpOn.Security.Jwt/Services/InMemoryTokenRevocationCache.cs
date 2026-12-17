using System.Collections.Concurrent;
using System.Collections.Frozen;
using Microsoft.Extensions.Options;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.Jwt;

/// <summary>
/// Bounded thread-safe L1 revocation and disabled-account store with fail-closed hydration tracking.
/// </summary>
public sealed class InMemoryTokenRevocationCache : ITokenRevocationCache
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revoked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _disabledAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxEntries;
    private volatile bool _isHydrated;
    private long _lastSyncedUtcTicks;

    public InMemoryTokenRevocationCache()
        : this(options: null)
    {
    }

    public InMemoryTokenRevocationCache(IOptions<EdgeSecurityOptions>? options)
    {
        int configuredMax = options?.Value.MaxRevokedEntries ?? 100_000;
        _maxEntries = configuredMax > 0 ? configuredMax : 100_000;
    }

    public bool IsHydrated => _isHydrated;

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

        if (_revoked.TryGetValue(sessionOrJwtId, out DateTimeOffset expiry))
        {
            if (expiry > DateTimeOffset.UtcNow)
                return ValueTask.FromResult(true);

            _revoked.TryRemove(sessionOrJwtId, out _);
        }

        return ValueTask.FromResult(false);
    }

    public ValueTask<bool> IsAccountDisabledAsync(string accountId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(accountId))
            return ValueTask.FromResult(true);

        return ValueTask.FromResult(_disabledAccounts.ContainsKey(accountId.Trim()));
    }

    public ValueTask MarkRevokedAsync(
        string sessionOrJwtId,
        DateTimeOffset expiresUtc,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(sessionOrJwtId))
        {
            EvictIfNeeded();
            _revoked[sessionOrJwtId] = expiresUtc;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask MarkAccountDisabledAsync(
        string accountId,
        bool isDisabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(accountId))
        {
            string normalized = accountId.Trim();
            if (isDisabled)
                _disabledAccounts[normalized] = 1;
            else
                _disabledAccounts.TryRemove(normalized, out _);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ApplySnapshotAsync(EdgeAuthSnapshotModel snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        _revoked.Clear();
        foreach (RevokedTokenSnapshotItem item in snapshot.RevokedTokens)
        {
            DateTime utcExpiry = item.ExpiresUtc.Kind == DateTimeKind.Utc
                ? item.ExpiresUtc
                : DateTime.SpecifyKind(item.ExpiresUtc, DateTimeKind.Utc);
            var expiryOffset = new DateTimeOffset(utcExpiry);

            if (!string.IsNullOrWhiteSpace(item.SessionOrJwtId) && expiryOffset > nowUtc)
            {
                if (_revoked.Count >= _maxEntries)
                    break;
                _revoked[item.SessionOrJwtId] = expiryOffset;
            }
        }

        _disabledAccounts.Clear();
        foreach (string accountId in snapshot.DisabledAccountIds)
        {
            if (!string.IsNullOrWhiteSpace(accountId))
                _disabledAccounts[accountId.Trim()] = 1;
        }

        Interlocked.Exchange(ref _lastSyncedUtcTicks, nowUtc.UtcTicks);
        _isHydrated = true;
        return ValueTask.CompletedTask;
    }

    private void EvictIfNeeded()
    {
        if (_revoked.Count < _maxEntries)
            return;

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, DateTimeOffset> kvp in _revoked)
        {
            if (kvp.Value <= nowUtc)
                _revoked.TryRemove(kvp.Key, out _);
        }

        if (_revoked.Count >= _maxEntries)
        {
            foreach (KeyValuePair<string, DateTimeOffset> kvp in _revoked.OrderBy(static x => x.Value).Take(_maxEntries / 10 + 1))
            {
                _revoked.TryRemove(kvp.Key, out _);
            }
        }
    }
}

/// <summary>
/// Fail-closed in-memory edge permission evaluator combining JWT bitwise masks,
/// <c>perm_ver</c> freshness checks, and replicated per-account exception overrides.
/// </summary>
public sealed class FailClosedEdgePermissionEvaluator : IEdgePermissionEvaluator
{
    private sealed record AccountPermissionState(
        long PermissionVersion,
        FrozenDictionary<string, bool> Overrides);

    private readonly ConcurrentDictionary<string, AccountPermissionState> _accountStates =
        new(StringComparer.OrdinalIgnoreCase);

    private long _catalogVersion;

    public long CatalogVersion => Interlocked.Read(ref _catalogVersion);

    public ValueTask<bool> IsAuthorizedAsync(
        string accountId,
        string permissionKey,
        long tokenPermissionVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(accountId) ||
            string.IsNullOrWhiteSpace(permissionKey) ||
            tokenPermissionVersion < 0)
        {
            return ValueTask.FromResult(false);
        }

        long catalogVer = Interlocked.Read(ref _catalogVersion);
        if (catalogVer > 0 && tokenPermissionVersion < catalogVer)
            return ValueTask.FromResult(false);

        if (_accountStates.TryGetValue(accountId.Trim(), out AccountPermissionState? state))
        {
            if (state.PermissionVersion > 0 && tokenPermissionVersion < state.PermissionVersion)
                return ValueTask.FromResult(false);

            if (state.Overrides.TryGetValue(permissionKey, out bool explicitAllow))
                return ValueTask.FromResult(explicitAllow);
        }

        return ValueTask.FromResult(true);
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

        if (_accountStates.TryGetValue(accountId.Trim(), out AccountPermissionState? state))
        {
            if (state.PermissionVersion > 0 && tokenPermissionVersion < state.PermissionVersion)
                return ValueTask.FromResult(false);

            if (state.Overrides.TryGetValue(controllerCode, out bool explicitAllow))
                return ValueTask.FromResult(explicitAllow);
        }

        if (basePermissionMask == 0 || controllerPermissionMask == 0)
            return ValueTask.FromResult(false);

        if ((basePermissionMask & controllerPermissionMask) == 0)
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

        Interlocked.Exchange(ref _catalogVersion, snapshot.CatalogVersion);
        _accountStates.Clear();

        foreach (AccountPermissionSnapshotItem item in snapshot.PermissionOverrides)
        {
            if (string.IsNullOrWhiteSpace(item.AccountId))
                continue;

            var overrides = item.Overrides is { Count: > 0 }
                ? item.Overrides.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
                : FrozenDictionary<string, bool>.Empty;

            _accountStates[item.AccountId.Trim()] = new AccountPermissionState(item.PermissionVersion, overrides);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InvalidateAccountAsync(
        string accountId,
        long? newPermissionVersion = null,
        IReadOnlyDictionary<string, bool>? overrides = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(accountId))
            return ValueTask.CompletedTask;

        string normalized = accountId.Trim();
        _accountStates.AddOrUpdate(
            normalized,
            _ => new AccountPermissionState(
                newPermissionVersion ?? 1,
                overrides is { Count: > 0 }
                    ? overrides.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
                    : FrozenDictionary<string, bool>.Empty),
            (_, existing) =>
            {
                long nextVer = newPermissionVersion ?? existing.PermissionVersion + 1;
                FrozenDictionary<string, bool> nextOverrides = overrides is not null
                    ? overrides.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
                    : existing.Overrides;
                return new AccountPermissionState(nextVer, nextOverrides);
            });

        return ValueTask.CompletedTask;
    }

    public ValueTask BumpCatalogVersionAsync(long catalogVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (catalogVersion > 0)
        {
            long current;
            do
            {
                current = Interlocked.Read(ref _catalogVersion);
                if (catalogVersion <= current)
                    break;
            } while (Interlocked.CompareExchange(ref _catalogVersion, catalogVersion, current) != current);
        }

        return ValueTask.CompletedTask;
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
                    await revocationCache.MarkRevokedAsync(invalidationEvent.SessionId, expiry, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(invalidationEvent.JwtId))
                    await revocationCache.MarkRevokedAsync(invalidationEvent.JwtId, expiry, cancellationToken).ConfigureAwait(false);
                break;
            }
            case EdgeAuthInvalidationType.AccountDisabled:
            {
                if (!string.IsNullOrWhiteSpace(invalidationEvent.AccountId))
                {
                    await revocationCache.MarkAccountDisabledAsync(
                        invalidationEvent.AccountId,
                        invalidationEvent.IsDisabled ?? true,
                        cancellationToken).ConfigureAwait(false);
                }
                break;
            }
            case EdgeAuthInvalidationType.PermissionUpdated:
            {
                if (!string.IsNullOrWhiteSpace(invalidationEvent.AccountId))
                {
                    await permissionEvaluator.InvalidateAccountAsync(
                        invalidationEvent.AccountId,
                        invalidationEvent.PermissionVersion,
                        invalidationEvent.PermissionOverrides,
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
