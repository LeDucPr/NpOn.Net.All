using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.Jwt.Services;

/// <summary>
/// Default HTTP <see cref="IEdgeAuthSnapshotClient"/> calling <see cref="EdgeSecurityOptions.SnapshotUri"/>
/// over an inter-service authenticated <see cref="HttpClient"/>. Returns <c>null</c> cleanly when unconfigured.
/// </summary>
public sealed class HttpEdgeAuthSnapshotClient(
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<EdgeSecurityOptions> securityOptions,
    ILogger<HttpEdgeAuthSnapshotClient>? logger = null) : IEdgeAuthSnapshotClient
{
    public const string HttpClientName = "NpOn.EdgeAuthSnapshot";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<HttpEdgeAuthSnapshotClient> _logger =
        logger ?? NullLogger<HttpEdgeAuthSnapshotClient>.Instance;

    public async Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(
        long? knownCatalogVersion = null,
        CancellationToken cancellationToken = default)
    {
        EdgeSecurityOptions opts = securityOptions.CurrentValue;
        if (string.IsNullOrWhiteSpace(opts.SnapshotUri) ||
            !Uri.TryCreate(opts.SnapshotUri, UriKind.Absolute, out Uri? baseUri))
        {
            return null;
        }

        if (opts.RequireHttpsMetadata &&
            !baseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Edge snapshot fetch blocked because RequireHttpsMetadata=true and SnapshotUri '{SnapshotUri}' is not HTTPS.",
                opts.SnapshotUri);
            return null;
        }

        Uri requestUri = knownCatalogVersion.HasValue && knownCatalogVersion.Value > 0
            ? AppendKnownCatalogVersion(baseUri, knownCatalogVersion.Value)
            : baseUri;

        HttpClient client = httpClientFactory.CreateClient(HttpClientName);
        using HttpResponseMessage response = await client.GetAsync(requestUri, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Edge auth snapshot request to '{Uri}' failed with HTTP {StatusCode}.",
                requestUri,
                (int)response.StatusCode);
            return null;
        }

        return await response.Content
            .ReadFromJsonAsync<EdgeAuthSnapshotModel>(JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    private static Uri AppendKnownCatalogVersion(Uri baseUri, long knownCatalogVersion)
    {
        var builder = new UriBuilder(baseUri);
        string param = $"knownCatalogVersion={knownCatalogVersion}";
        builder.Query = string.IsNullOrWhiteSpace(builder.Query)
            ? param
            : $"{builder.Query.TrimStart('?')}&{param}";
        return builder.Uri;
    }
}

/// <summary>
/// Reusable DAG-clean background service hydrating <see cref="ITokenRevocationCache"/> and
/// <see cref="IEdgePermissionEvaluator"/> via <see cref="IEdgeAuthSnapshotClient"/> and optional
/// <see cref="IEdgeAuthInvalidationTransport"/>. No-ops cleanly when neither is configured.
/// </summary>
public sealed class EdgeAuthSyncHostedService(
    ITokenRevocationCache revocationCache,
    IEdgePermissionEvaluator permissionEvaluator,
    IEdgeAuthInvalidationSubscriber invalidationSubscriber,
    IOptions<EdgeSecurityOptions> securityOptions,
    ILogger<EdgeAuthSyncHostedService>? logger = null,
    IEdgeAuthSnapshotClient? snapshotClient = null,
    IEdgeAuthInvalidationTransport? invalidationTransport = null) : IHostedService, IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly ILogger<EdgeAuthSyncHostedService> _logger =
        logger ?? NullLogger<EdgeAuthSyncHostedService>.Instance;

    private CancellationTokenSource? _cts;
    private Task? _syncLoopTask;
    private Task? _transportTask;
    private int _disposed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken runToken = _cts.Token;

        bool hasConfiguredSnapshotUri = !string.IsNullOrWhiteSpace(securityOptions.Value.SnapshotUri);
        bool hasCustomSnapshotClient = snapshotClient is not null && snapshotClient is not HttpEdgeAuthSnapshotClient;

        if (hasConfiguredSnapshotUri || hasCustomSnapshotClient)
        {
            _syncLoopTask = Task.Run(() => RunSnapshotSyncLoopAsync(runToken), runToken);
        }

        if (invalidationTransport is not null)
        {
            _transportTask = Task.Run(
                () => RunTransportLoopAsync(runToken),
                runToken);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is not null)
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        if (_syncLoopTask is not null)
        {
            await Task.WhenAny(_syncLoopTask, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken))
                .ConfigureAwait(false);
        }

        if (_transportTask is not null)
        {
            await Task.WhenAny(_transportTask, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken))
                .ConfigureAwait(false);
        }
    }

    public async Task<bool> SyncSnapshotOnceAsync(CancellationToken cancellationToken = default)
    {
        if (snapshotClient is null)
            return false;

        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long? knownCatalogVersion = permissionEvaluator.CatalogVersion > 0
                ? permissionEvaluator.CatalogVersion
                : null;

            EdgeAuthSnapshotModel? snapshot = await snapshotClient
                .FetchSnapshotAsync(knownCatalogVersion, cancellationToken)
                .ConfigureAwait(false);

            if (snapshot is null)
                return false;

            await revocationCache.ApplySnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
            await permissionEvaluator.ApplyPermissionSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Edge auth L1 snapshot hydrated: Revoked={RevokedCount}, Disabled={DisabledCount}, Overrides={OverrideCount}, CatalogVersion={CatalogVersion}.",
                snapshot.RevokedTokens.Count,
                snapshot.DisabledAccountIds.Count,
                snapshot.PermissionOverrides.Count,
                snapshot.CatalogVersion);

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Edge auth snapshot sync failed; retaining existing L1 state.");
            return false;
        }
        finally
        {
            try { _syncLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task RunSnapshotSyncLoopAsync(CancellationToken cancellationToken)
    {
        int retryDelaySeconds = 2;
        while (!cancellationToken.IsCancellationRequested)
        {
            bool synced = await SyncSnapshotOnceAsync(cancellationToken).ConfigureAwait(false);
            int maxStaleSeconds = Math.Max(1, securityOptions.Value.MaxStaleWindowSeconds);
            int refreshIntervalSeconds = Math.Clamp(Math.Max(1, maxStaleSeconds / 2), 1, 120);

            int waitSeconds = synced ? refreshIntervalSeconds : retryDelaySeconds;
            retryDelaySeconds = synced ? 2 : Math.Min(retryDelaySeconds * 2, 30);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunTransportLoopAsync(CancellationToken cancellationToken)
    {
        if (invalidationTransport is null)
            return;

        try
        {
            await invalidationTransport.RunAsync(
                invalidationSubscriber.HandleInvalidationAsync,
                SyncSnapshotOnceAsync,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Edge auth invalidation transport terminated unexpectedly.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_cts is not null)
        {
            try { _cts.Cancel(); } catch { }
            _cts.Dispose();
        }

        _syncLock.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_cts is not null)
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }

        _syncLock.Dispose();
    }
}
