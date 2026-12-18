using NpOn.Security.Jwt;

namespace NpOn.Security.EdgeSync;

/// <summary>
/// Transport abstraction fetching the cold-start Edge auth snapshot without coupling <c>NpOn.Platform</c>
/// to specific RPC or broker implementations.
/// </summary>
public interface IEdgeAuthSnapshotClient
{
    /// <summary>
    /// Indicates whether this snapshot client is configured and capable of fetching snapshots.
    /// Defaults to <c>true</c> so custom clients and decorators participate in background hydration automatically.
    /// </summary>
    bool IsConfigured => true;

    Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(
        long? knownCatalogVersion = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport abstraction subscribing to real-time Edge auth invalidation events (e.g., RabbitMQ fanout)
/// without referencing broker packages from <c>NpOn.Platform</c>.
/// </summary>
public interface IEdgeAuthInvalidationTransport
{
    Task RunAsync(
        Func<EdgeAuthInvalidationEvent, CancellationToken, ValueTask> onInvalidation,
        Func<CancellationToken, Task> onResyncRequested,
        CancellationToken cancellationToken);
}

/// <summary>
/// Canonical permission catalog entry discovered from an MVC controller or gRPC service endpoint.
/// </summary>
public sealed record PermissionCatalogEntry
{
    public PermissionCatalogEntry()
    {
    }

    public string HostCode { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public long Permission { get; init; }
    public long RequiredPermission { get; init; }
    public string? Description { get; init; }
    public Guid VersionId { get; init; }
}

/// <summary>
/// Deterministic sorted content-hash permission catalog batch for a single host service.
/// </summary>
public sealed record PermissionCatalogSyncBatch
{
    public PermissionCatalogSyncBatch()
    {
    }

    public string HostCode { get; init; } = string.Empty;
    public Guid VersionId { get; init; }
    public IReadOnlyList<PermissionCatalogEntry> Entries { get; init; } = [];
}

/// <summary>
/// Transport abstraction delivering a host's sorted permission catalog batch to AccountService.
/// </summary>
public interface IPermissionCatalogSyncTransport
{
    Task<bool> SyncCatalogAsync(
        PermissionCatalogSyncBatch batch,
        CancellationToken cancellationToken = default);
}
