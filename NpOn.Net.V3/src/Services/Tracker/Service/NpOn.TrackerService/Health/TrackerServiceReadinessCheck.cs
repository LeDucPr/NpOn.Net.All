using NpOn.Hosting.AspNetCore;
using NpOn.LocalQueryCatalog;
using NpOn.Hosting.AspNetCore.Health;

namespace MicroServices.Tracker.Service.NpOn.TrackerService.Health;

/// <summary>
/// Readiness check verifying that <see cref="ILocalQueryCatalogClient"/> loaded its ClickHouse queries.
/// </summary>
public sealed class TrackerServiceReadinessCheck(ILocalQueryCatalogClient catalogClient) : IReadinessCheck
{
    public string Name => "TrackerService";

    public ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        return catalogClient.Count > 0
            ? ValueTask.FromResult(ReadinessCheckResult.Ready(Name, $"CatalogQueries={catalogClient.Count}"))
            : ValueTask.FromResult(ReadinessCheckResult.Unready(Name, "LocalQueryCatalog is empty."));
    }
}
