using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NpOn.Security.EdgeSync.Services;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.EdgeSync;

/// <summary>
/// Dependency injection extensions for DAG-clean Edge auth snapshot hydration,
/// invalidation transport wiring, and sorted content-hash permission catalog sync.
/// </summary>
public static class NpOnSecurityEdgeSyncServiceCollectionExtensions
{
    /// <summary>
    /// Registers DAG-clean Edge auth snapshot hydration and invalidation sync services
    /// using <see cref="HttpEdgeAuthSnapshotClient"/> as fallback (no-op unless <see cref="EdgeSecurityOptions.SnapshotUri"/>
    /// is configured or a custom <see cref="IEdgeAuthSnapshotClient"/> is registered before calling this method).
    /// </summary>
    public static IServiceCollection AddNpOnEdgeAuthSync(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<EdgeSecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddNpOnEdgeSecurity(configuration, EdgeSecurityOptions.SectionName, configure);
        services.AddHttpClient(HttpEdgeAuthSnapshotClient.HttpClientName);
        services.TryAddSingleton<IEdgeAuthSnapshotClient, HttpEdgeAuthSnapshotClient>();
        services.AddHostedService<EdgeAuthSyncHostedService>();
        return services;
    }

    /// <summary>
    /// Registers sorted content-hash permission catalog discovery and non-blocking startup sync
    /// using <see cref="HttpPermissionCatalogSyncTransport"/> as fallback unless a custom
    /// <see cref="IPermissionCatalogSyncTransport"/> (e.g., gRPC or in-process) is registered first.
    /// </summary>
    public static IServiceCollection AddNpOnPermissionCatalogSync(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<EdgeSecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddNpOnEdgeSecurity(configuration, EdgeSecurityOptions.SectionName, configure);
        services.AddHttpClient(HttpPermissionCatalogSyncTransport.HttpClientName);
        services.TryAddSingleton<IPermissionCatalogSyncTransport, HttpPermissionCatalogSyncTransport>();
        services.TryAddSingleton<PermissionCatalogSyncService>();
        services.AddHostedService<PermissionCatalogSyncHostedService>();
        return services;
    }
}
