using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.EdgeSync.Services;

/// <summary>
/// Optional HTTP <see cref="IEdgeAuthSnapshotClient"/> calling <see cref="EdgeSecurityOptions.SnapshotUri"/>
/// over a named <see cref="HttpClient"/>. Returns <c>null</c> cleanly when unconfigured.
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

    public bool IsConfigured => !string.IsNullOrWhiteSpace(securityOptions.CurrentValue.SnapshotUri);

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
/// Reusable DAG-clean <see cref="BackgroundService"/> hydrating <see cref="ITokenRevocationCache"/> and
/// <see cref="IEdgePermissionEvaluator"/> via <see cref="IEdgeAuthSnapshotClient"/> and optional
/// <see cref="IEdgeAuthInvalidationTransport"/>. Uses <see cref="BackgroundService"/> shutdown token lifecycle
/// (never linked to <c>IHostedService.StartAsync</c>'s startup cancellation token) and capability checks
/// (<see cref="IEdgeAuthSnapshotClient.IsConfigured"/>) so decorators work seamlessly.
/// </summary>
public sealed class EdgeAuthSyncHostedService(
    ITokenRevocationCache revocationCache,
    IEdgePermissionEvaluator permissionEvaluator,
    IEdgeAuthInvalidationSubscriber invalidationSubscriber,
    IOptions<EdgeSecurityOptions> securityOptions,
    ILogger<EdgeAuthSyncHostedService>? logger = null,
    IEdgeAuthSnapshotClient? snapshotClient = null,
    IEdgeAuthInvalidationTransport? invalidationTransport = null,
    IHostApplicationLifetime? hostApplicationLifetime = null) : BackgroundService
{
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly ILogger<EdgeAuthSyncHostedService> _logger =
        logger ?? NullLogger<EdgeAuthSyncHostedService>.Instance;

    private int _disposed;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // NEVER link long-running sync/transport loops to IHostedService.StartAsync's startup abort token.
        CancellationToken lifecycleToken = hostApplicationLifetime?.ApplicationStopping ?? CancellationToken.None;
        return base.StartAsync(lifecycleToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var runningLoops = new List<Task>(2);

        if (snapshotClient is { IsConfigured: true })
        {
            runningLoops.Add(Task.Run(() => RunSnapshotSyncLoopAsync(stoppingToken), stoppingToken));
        }

        if (invalidationTransport is not null)
        {
            runningLoops.Add(Task.Run(() => RunTransportLoopAsync(stoppingToken), stoppingToken));
        }

        if (runningLoops.Count == 0)
            return;

        await Task.WhenAll(runningLoops).ConfigureAwait(false);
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

    private async Task RunSnapshotSyncLoopAsync(CancellationToken stoppingToken)
    {
        int retryDelaySeconds = 2;
        while (!stoppingToken.IsCancellationRequested)
        {
            bool synced = await SyncSnapshotOnceAsync(stoppingToken).ConfigureAwait(false);
            int maxStaleSeconds = Math.Max(1, securityOptions.Value.MaxStaleWindowSeconds);
            int refreshIntervalSeconds = Math.Clamp(Math.Max(1, maxStaleSeconds / 2), 1, 120);

            int waitSeconds = synced ? refreshIntervalSeconds : retryDelaySeconds;
            retryDelaySeconds = synced ? 2 : Math.Min(retryDelaySeconds * 2, 30);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunTransportLoopAsync(CancellationToken stoppingToken)
    {
        if (invalidationTransport is null)
            return;

        try
        {
            await invalidationTransport.RunAsync(
                invalidationSubscriber.HandleInvalidationAsync,
                SyncSnapshotOnceAsync,
                stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Edge auth invalidation transport terminated unexpectedly.");
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _syncLock.Dispose();
        }

        base.Dispose();
    }
}
