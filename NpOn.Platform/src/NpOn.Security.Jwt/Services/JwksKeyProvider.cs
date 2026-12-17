using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.Jwt.Services;

/// <summary>
/// Provides asymmetric JWKS signing keys with single-flight coalesced refresh,
/// rotation overlap retention, and last-known-good preservation during outages.
/// </summary>
public interface IJwksKeyProvider
{
    ValueTask<IReadOnlyCollection<SecurityKey>> GetSigningKeysAsync(
        string? kid = null,
        CancellationToken cancellationToken = default);

    IReadOnlyCollection<SecurityKey> GetSigningKeys(string? kid = null);

    void UpdateKeys(IEnumerable<SecurityKey> keys);
}

public sealed class JwksKeyProvider : IJwksKeyProvider, IDisposable
{
    private sealed record RetainedKeyEntry(SecurityKey Key, DateTimeOffset RetainUntilUtc);

    private readonly IOptionsMonitor<EdgeSecurityOptions>? _optionsMonitor;
    private readonly EdgeSecurityOptions _fallbackOptions;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _ownedHttpClient;
    private readonly ILogger<JwksKeyProvider> _logger;

    private readonly ConcurrentDictionary<string, RetainedKeyEntry> _keys = new(StringComparer.Ordinal);
    private readonly Lock _flightLock = new();
    private Task<IReadOnlyCollection<SecurityKey>>? _inflightRefresh;

    private DateTimeOffset _lastSuccessUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAttemptUtc = DateTimeOffset.MinValue;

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

        bool hasKeys = !_keys.IsEmpty;
        bool cacheExpired = nowUtc - _lastSuccessUtc >= TimeSpan.FromSeconds(Math.Max(5, opts.JwksRefreshIntervalSeconds));
        bool unknownKid = !string.IsNullOrWhiteSpace(kid) && !_keys.ContainsKey(kid);
        bool cooldownElapsed = nowUtc - _lastAttemptUtc >= TimeSpan.FromSeconds(Math.Max(1, opts.JwksRefreshCooldownSeconds));

        if (!hasKeys || cacheExpired || (unknownKid && cooldownElapsed))
        {
            Task<IReadOnlyCollection<SecurityKey>> refreshTask = GetOrStartSingleFlightRefresh(opts, cancellationToken);
            if (!hasKeys || unknownKid)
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
        ApplyFetchedKeys(keys.ToList(), opts, DateTimeOffset.UtcNow);
    }

    private Task<IReadOnlyCollection<SecurityKey>> GetOrStartSingleFlightRefresh(
        EdgeSecurityOptions opts,
        CancellationToken cancellationToken)
    {
        lock (_flightLock)
        {
            if (_inflightRefresh is not null && !_inflightRefresh.IsCompleted)
            {
                return _inflightRefresh;
            }

            _inflightRefresh = RefreshFromJwksUriAsync(opts, cancellationToken);
            return _inflightRefresh;
        }
    }

    private async Task<IReadOnlyCollection<SecurityKey>> RefreshFromJwksUriAsync(
        EdgeSecurityOptions opts,
        CancellationToken cancellationToken)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        _lastAttemptUtc = nowUtc;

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
                ApplyFetchedKeys(signingKeys.ToArray(), opts, DateTimeOffset.UtcNow);
                _lastSuccessUtc = DateTimeOffset.UtcNow;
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

        var fetchedKids = new HashSet<string>(StringComparer.Ordinal);
        foreach (SecurityKey key in fetchedKeys)
        {
            string keyId = ResolveKeyIdentifier(key);
            fetchedKids.Add(keyId);
            _keys[keyId] = new RetainedKeyEntry(key, DateTimeOffset.MaxValue);
        }

        TimeSpan overlapWindow = TimeSpan.FromSeconds(Math.Max(60, opts.KeyOverlapRetentionSeconds));
        foreach (KeyValuePair<string, RetainedKeyEntry> existing in _keys)
        {
            if (fetchedKids.Contains(existing.Key))
                continue;

            if (existing.Value.RetainUntilUtc == DateTimeOffset.MaxValue)
            {
                _keys[existing.Key] = existing.Value with { RetainUntilUtc = nowUtc.Add(overlapWindow) };
            }
            else if (existing.Value.RetainUntilUtc <= nowUtc)
            {
                _keys.TryRemove(existing.Key, out _);
            }
        }
    }

    private IReadOnlyCollection<SecurityKey> SnapshotActiveKeys(DateTimeOffset nowUtc)
    {
        var active = new List<SecurityKey>(_keys.Count);
        foreach (KeyValuePair<string, RetainedKeyEntry> kvp in _keys)
        {
            if (kvp.Value.RetainUntilUtc > nowUtc)
            {
                active.Add(kvp.Value.Key);
            }
            else
            {
                _keys.TryRemove(kvp.Key, out _);
            }
        }

        return active;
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
