using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NpOn.Observability.Tracker.Interceptors;
using NpOn.Observability.Tracker.Metrics;
using NpOn.Observability.Tracker.Options;

namespace NpOn.Observability.Tracker.Extensions;

/// <summary>
/// Middleware and Prometheus metrics endpoint extensions for the Tracker telemetry pipeline.
/// </summary>
public static class TrackerLogAppExtensions
{
    public static IApplicationBuilder UseTrackerGatewayLogging(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        TrackerPipelineOptions? options = app.ApplicationServices.GetService<IOptions<TrackerPipelineOptions>>()?.Value;

        return options is { Enabled: false }
            ? app
            : app.UseMiddleware<TrackerGatewayLoggingMiddleware>();
    }

    public static IEndpointRouteBuilder MapTrackerClientMetrics(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/metrics")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet(pattern, (TrackerClientMetrics metrics) =>
                Results.Text(metrics.Collect(), "text/plain; version=0.0.4"))
            .AllowAnonymous();
        return endpoints;
    }
}
