using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace NpOn.Hosting.AspNetCore;

/// <summary>
/// Result of an individual Kubernetes/host readiness probe check.
/// </summary>
public sealed record ReadinessCheckResult
{
    public ReadinessCheckResult()
    {
    }

    public string Name { get; init; } = string.Empty;
    public bool IsReady { get; init; }
    public string? Reason { get; init; }

    public static ReadinessCheckResult Ready(string name, string? reason = null) => new()
    {
        Name = name,
        IsReady = true,
        Reason = reason
    };

    public static ReadinessCheckResult Unready(string name, string? reason = null) => new()
    {
        Name = name,
        IsReady = false,
        Reason = reason
    };
}

/// <summary>
/// Pluggable readiness check evaluated by <c>/healthz/ready</c>.
/// </summary>
public interface IReadinessCheck
{
    string Name { get; }
    ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// DI and endpoint mapping helpers for split liveness (<c>/healthz/live</c>) and readiness (<c>/healthz/ready</c>) probes.
/// </summary>
public static class HostingReadinessExtensions
{
    public static IServiceCollection AddNpOnReadinessCheck<TCheck>(this IServiceCollection services)
        where TCheck : class, IReadinessCheck
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReadinessCheck, TCheck>());
        return services;
    }

    public static IServiceCollection AddNpOnReadinessCheck(
        this IServiceCollection services,
        Func<IServiceProvider, IReadinessCheck> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        services.AddSingleton(factory);
        return services;
    }

    public static IEndpointRouteBuilder MapNpOnHealthEndpoints(
        this IEndpointRouteBuilder endpoints,
        string serviceName)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/healthz", () => Results.Ok(new { status = "healthy", service = serviceName }))
            .AllowAnonymous();

        endpoints.MapGet("/healthz/live", () => Results.Ok(new { status = "live", service = serviceName }))
            .AllowAnonymous();

        endpoints.MapGet("/healthz/ready", async (HttpContext httpContext) =>
        {
            IEnumerable<IReadinessCheck> checks = httpContext.RequestServices.GetServices<IReadinessCheck>();
            var results = new List<ReadinessCheckResult>();
            bool allReady = true;

            foreach (IReadinessCheck check in checks)
            {
                ReadinessCheckResult result;
                try
                {
                    result = await check.CheckAsync(httpContext.RequestAborted).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result = ReadinessCheckResult.Unready(check.Name, ex.Message);
                }

                results.Add(result);
                if (!result.IsReady)
                    allReady = false;
            }

            if (allReady)
            {
                return Results.Ok(new
                {
                    status = "ready",
                    service = serviceName,
                    checks = results
                });
            }

            return Results.Json(
                new
                {
                    status = "unready",
                    service = serviceName,
                    checks = results
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        return endpoints;
    }
}
