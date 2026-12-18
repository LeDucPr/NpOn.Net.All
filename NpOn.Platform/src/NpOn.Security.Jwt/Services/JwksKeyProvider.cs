using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.Jwt.Services;

/// <summary>
/// Provides asymmetric JWKS signing keys with single-flight coalesced refresh,
/// rotation overlap retention, cooldown storm protection, and last-known-good preservation during outages.
/// </summary>
public interface IJwksKeyProvider
{
    /// <summary>
    /// Allocation-free check indicating whether at least one unexpired signing key is currently cached.
    /// </summary>
    bool HasCachedSigningKeys => false;

    ValueTask<IReadOnlyCollection<SecurityKey>> GetSigningKeysAsync(
        string? kid = null,
        CancellationToken cancellationToken = default);

    IReadOnlyCollection<SecurityKey> GetSigningKeys(string? kid = null);

    void UpdateKeys(IEnumerable<SecurityKey> keys);
}

public sealed class JwksKeyProvider : IJwksKeyProvider, IDisposable
{
    private sealed record RetainedKeyEntry(SecurityKey Key, long RetainUntilUtcTicks);

    private readonly IOptionsMonitor<EdgeSecurityOptions>? _optionsMonitor;
    private readonly EdgeSecurityOptions _fallbackOptions;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _ownedHttpClient;
    private readonly ILogger<JwksKeyProvider> _logger;

    private readonly ConcurrentDictionary<string, RetainedKeyEntry> _keys = new(StringComparer.Ordinal);
    private readonly Lock _flightLock = new();
    private readonly Lock _keyMutationLock = new();
    private Task<IReadOnlyCollection<SecurityKey>>? _inflightRefresh;

    private RetainedKeyEntry[] _retainedSnapshot = [];
    private SecurityKey[] _activeKeysCache = [];
    private long _earliestRetainExpiryUtcTicks = long.MaxValue;
    private long _lastSuccessUtcTicks;
    private long _lastAttemptUtcTicks;

    public JwksKeyProvider(
        IOptionsMonitor<EdgeSecurityOptions>? optionsMonitor = null,
        IHttpClientFactory? httpClientFactory = null,
        ILogger<JwksKeyProvider>? logger = null,
        HttpMessageHandler? customHandler = null)
    {
        _optionsMonitor = optionsMonitor;
        _fallbackOptions = new EdgeSecurityOptions();
        _httpClientFactory = httpClientFactory;
        _logger = logger ?? NullLogger<JwksKeyProvider>.Instance;

        if (customHandler is not null)
        {
            _ownedHttpClient = new HttpClient(customHandler, disposeHandler: false);
        }
        else if (_httpClientFactory is null)
        {
            _ownedHttpClient = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        }
    }

    public bool HasCachedSigningKeys
    {
        get
        {
            RetainedKeyEntry[] entries = Volatile.Read(ref _retainedSnapshot);
            if (entries.Length == 0)
                return false;

            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            if (nowTicks < Volatile.Read(ref _earliestRetainExpiryUtcTicks))
                return true;

            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i].RetainUntilUtcTicks > nowTicks)
                    return true;
            }

            return false;
        }
    }

    public IReadOnlyCollection<SecurityKey> GetSigningKeys(string? kid = null)
    {
        return GetSigningKeysAsync(kid, CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    public ValueTask<IReadOnlyCollection<SecurityKey>> GetSigningKeysAsync(
        string? kid = null,
        CancellationToken cancellationToken = default)
    {
        EdgeSecurityOptions opts = _optionsMonitor?.CurrentValue ?? _fallbackOptions;
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        long nowTicks = nowUtc.UtcTicks;

        bool hasKeys = HasCachedSigningKeys;
        long lastSuccessTicks = Volatile.Read(ref _lastSuccessUtcTicks);
        long lastAttemptTicks = Volatile.Read(ref _lastAttemptUtcTicks);

        bool cacheExpired = lastSuccessTicks == 0 ||
                            nowTicks - lastSuccessTicks >= TimeSpan.FromSeconds(Math.Max(5, opts.JwksRefreshIntervalSeconds)).Ticks;
        bool unknownKid = !string.IsNullOrWhiteSpace(kid) && !_keys.ContainsKey(kid);
        bool cooldownElapsed = lastAttemptTicks == 0 ||
                               nowTicks - lastAttemptTicks >= TimeSpan.FromSeconds(Math.Max(1, opts.JwksRefreshCooldownSeconds)).Ticks;

        if (!hasKeys)
        {
            Task<IReadOnlyCollection<SecurityKey>>? inflight = TryJoinOrStartRefresh(
                opts,
                allowStart: cooldownElapsed,
                cancellationToken);

            if (inflight is not null)
            {
                return new ValueTask<IReadOnlyCollection<SecurityKey>>(inflight);
            }

            return ValueTask.FromResult<IReadOnlyCollection<SecurityKey>>(Array.Empty<SecurityKey>());
        }

        if ((cacheExpired || unknownKid) && cooldownElapsed)
        {
            Task<IReadOnlyCollection<SecurityKey>>? refreshTask = TryJoinOrStartRefresh(
                opts,
                allowStart: true,
                cancellationToken);
            if (unknownKid && refreshTask is not null)
            {
                return new ValueTask<IReadOnlyCollection<SecurityKey>>(refreshTask);
            }
        }

        return ValueTask.FromResult(SnapshotActiveKeys(nowUtc));
    }

    public void UpdateKeys(IEnumerable<SecurityKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        EdgeSecurityOptions opts = _optionsMonitor?.CurrentValue ?? _fallbackOptions;
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        SecurityKey[] keyArray = keys as SecurityKey[] ?? keys.ToArray();
        ApplyFetchedKeys(keyArray, opts, nowUtc);
        if (keyArray.Length > 0)
        {
            Interlocked.Exchange(ref _lastSuccessUtcTicks, nowUtc.UtcTicks);
        }
    }

    private Task<IReadOnlyCollection<SecurityKey>>? TryJoinOrStartRefresh(
        EdgeSecurityOptions opts,
        bool allowStart,
        CancellationToken cancellationToken)
    {
        lock (_flightLock)
        {
            if (_inflightRefresh is not null && !_inflightRefresh.IsCompleted)
            {
                return _inflightRefresh;
            }

            if (!allowStart)
            {
                return null;
            }

            // Re-check cooldown inside the single-flight lock so concurrent cold-start callers cannot bypass it.
            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            long lastAttemptTicks = Volatile.Read(ref _lastAttemptUtcTicks);
            long cooldownTicks = TimeSpan.FromSeconds(Math.Max(1, opts.JwksRefreshCooldownSeconds)).Ticks;
            if (lastAttemptTicks != 0 && nowTicks - lastAttemptTicks < cooldownTicks)
            {
                return null;
            }

            Interlocked.Exchange(ref _lastAttemptUtcTicks, nowTicks);
            _inflightRefresh = RefreshFromJwksUriAsync(opts, cancellationToken);
            return _inflightRefresh;
        }
    }

    private async Task<IReadOnlyCollection<SecurityKey>> RefreshFromJwksUriAsync(
        EdgeSecurityOptions opts,
        CancellationToken cancellationToken)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        try
        {
            if (string.IsNullOrWhiteSpace(opts.JwksUri) ||
                !Uri.TryCreate(opts.JwksUri, UriKind.Absolute, out Uri? jwksUri))
            {
                return SnapshotActiveKeys(nowUtc);
            }

            if (opts.RequireHttpsMetadata &&
                !jwksUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("JWKS refresh blocked because RequireHttpsMetadata=true and JwksUri '{JwksUri}' is not HTTPS.", opts.JwksUri);
                return SnapshotActiveKeys(nowUtc);
            }

            HttpClient client = _httpClientFactory?.CreateClient(nameof(JwksKeyProvider)) ?? _ownedHttpClient!;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, opts.JwksRequestTimeoutSeconds)));

            string json = await client.GetStringAsync(jwksUri, timeoutCts.Token).ConfigureAwait(false);
            var jwks = new JsonWebKeySet(json);
            IList<SecurityKey> signingKeys = jwks.GetSigningKeys();

            if (signingKeys.Count > 0)
            {
                DateTimeOffset completedUtc = DateTimeOffset.UtcNow;
                ApplyFetchedKeys(signingKeys.ToArray(), opts, completedUtc);
                Interlocked.Exchange(ref _lastSuccessUtcTicks, completedUtc.UtcTicks);
            }
            else
            {
                _logger.LogWarning("JWKS endpoint '{JwksUri}' returned zero signing keys; retaining last-known-good keys.", opts.JwksUri);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "JWKS refresh from '{JwksUri}' failed; retaining last-known-good keys.", opts.JwksUri);
        }

        return SnapshotActiveKeys(DateTimeOffset.UtcNow);
    }

    private void ApplyFetchedKeys(
        IReadOnlyCollection<SecurityKey> fetchedKeys,
        EdgeSecurityOptions opts,
        DateTimeOffset nowUtc)
    {
        if (fetchedKeys.Count == 0)
            return;

        lock (_keyMutationLock)
        {
            var fetchedKids = new HashSet<string>(StringComparer.Ordinal);
            foreach (SecurityKey key in fetchedKeys)
            {
                string keyId = ResolveKeyIdentifier(key);
                fetchedKids.Add(keyId);
                _keys[keyId] = new RetainedKeyEntry(key, long.MaxValue);
            }

            long nowTicks = nowUtc.UtcTicks;
            long retainUntilTicks = nowUtc.AddSeconds(Math.Max(60, opts.KeyOverlapRetentionSeconds)).UtcTicks;

            foreach (KeyValuePair<string, RetainedKeyEntry> existing in _keys)
            {
                if (fetchedKids.Contains(existing.Key))
                    continue;

                if (existing.Value.RetainUntilUtcTicks == long.MaxValue)
                {
                    _keys[existing.Key] = existing.Value with { RetainUntilUtcTicks = retainUntilTicks };
                }
                else if (existing.Value.RetainUntilUtcTicks <= nowTicks)
                {
                    _keys.TryRemove(existing.Key, out _);
                }
            }

            RebuildActiveSnapshotsLocked(nowTicks);
        }
    }

    private IReadOnlyCollection<SecurityKey> SnapshotActiveKeys(DateTimeOffset nowUtc)
    {
        long nowTicks = nowUtc.UtcTicks;
        if (nowTicks < Volatile.Read(ref _earliestRetainExpiryUtcTicks))
        {
            return Volatile.Read(ref _activeKeysCache);
        }

        lock (_keyMutationLock)
        {
            foreach (KeyValuePair<string, RetainedKeyEntry> kvp in _keys)
            {
                if (kvp.Value.RetainUntilUtcTicks <= nowTicks)
                {
                    _keys.TryRemove(kvp.Key, out _);
                }
            }

            RebuildActiveSnapshotsLocked(nowTicks);
            return _activeKeysCache;
        }
    }

    private void RebuildActiveSnapshotsLocked(long nowTicks)
    {
        var entries = new List<RetainedKeyEntry>(_keys.Count);
        var keys = new List<SecurityKey>(_keys.Count);
        long earliestExpiry = long.MaxValue;

        foreach (KeyValuePair<string, RetainedKeyEntry> kvp in _keys)
        {
            if (kvp.Value.RetainUntilUtcTicks > nowTicks)
            {
                entries.Add(kvp.Value);
                keys.Add(kvp.Value.Key);
                if (kvp.Value.RetainUntilUtcTicks < earliestExpiry)
                    earliestExpiry = kvp.Value.RetainUntilUtcTicks;
            }
        }

        Volatile.Write(ref _retainedSnapshot, entries.ToArray());
        Volatile.Write(ref _activeKeysCache, keys.ToArray());
        Volatile.Write(ref _earliestRetainExpiryUtcTicks, earliestExpiry);
    }

    private static string ResolveKeyIdentifier(SecurityKey key)
    {
        if (!string.IsNullOrWhiteSpace(key.KeyId))
            return key.KeyId;

        byte[] thumbprint = key.ComputeJwkThumbprint();
        return Base64UrlEncoder.Encode(thumbprint);
    }

    public void Dispose()
    {
        _ownedHttpClient?.Dispose();
    }
}
