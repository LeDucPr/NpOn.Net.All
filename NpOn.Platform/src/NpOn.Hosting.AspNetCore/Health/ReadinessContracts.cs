using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace NpOn.Hosting.AspNetCore.Health;

/// <summary>
/// Options configuring bounded timeout behavior for readiness probe execution.
/// </summary>
public sealed record NpOnReadinessOptions
{
    public const string SectionName = "Health:Readiness";
    public const int DefaultPerCheckTimeoutSeconds = 5;

    /// <summary>
    /// Maximum duration in seconds allowed for any individual readiness check before failing with <c>check_timed_out</c>.
    /// </summary>
    [Range(1, 300)]
    public int PerCheckTimeoutSeconds { get; set; } = DefaultPerCheckTimeoutSeconds;
}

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
/// Pluggable readiness check evaluated by <c>/healthz/ready</c> and bridged onto standard
/// <see cref="IHealthCheck"/> under the <c>"ready"</c> tag.
/// </summary>
public interface IReadinessCheck
{
    string Name { get; }
    ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Standard <see cref="IHealthCheck"/> adapter executing all registered <see cref="IReadinessCheck"/> probes
/// in parallel with bounded per-check timeouts and sanitized error reporting (never leaking raw exception messages).
/// </summary>
public sealed class NpOnReadinessHealthCheck(
    IEnumerable<IReadinessCheck> checks,
    IOptions<NpOnReadinessOptions>? options = null,
    ILogger<NpOnReadinessHealthCheck>? logger = null) : IHealthCheck
{
    public const string RegistrationName = "npon.readiness";
    public const string ReadyTag = "ready";
    public const string CheckFailedReason = "check_failed";
    public const string CheckTimedOutReason = "check_timed_out";

    private readonly IReadinessCheck[] _checks = checks.ToArray();
    private readonly ILogger<NpOnReadinessHealthCheck> _logger =
        logger ?? NullLogger<NpOnReadinessHealthCheck>.Instance;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        TimeSpan perCheckTimeout = ResolvePerCheckTimeout(options?.Value, overrideTimeout: null);
        ReadinessCheckResult[] results = await ExecuteChecksInParallelAsync(
            _checks,
            perCheckTimeout,
            _logger,
            cancellationToken).ConfigureAwait(false);

        var data = new Dictionary<string, object>(results.Length, StringComparer.OrdinalIgnoreCase);
        bool allReady = true;
        foreach (ReadinessCheckResult result in results)
        {
            string key = string.IsNullOrWhiteSpace(result.Name) ? "unnamed" : result.Name;
            data[key] = result.IsReady ? "ready" : (string.IsNullOrWhiteSpace(result.Reason) ? "unready" : result.Reason);
            if (!result.IsReady)
                allReady = false;
        }

        return allReady
            ? HealthCheckResult.Healthy("ready", data)
            : HealthCheckResult.Unhealthy("unready", data: data);
    }

    internal static TimeSpan ResolvePerCheckTimeout(NpOnReadinessOptions? options, TimeSpan? overrideTimeout)
    {
        if (overrideTimeout.HasValue && overrideTimeout.Value > TimeSpan.Zero)
            return overrideTimeout.Value;

        int seconds = options?.PerCheckTimeoutSeconds ?? NpOnReadinessOptions.DefaultPerCheckTimeoutSeconds;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 300));
    }

    internal static async Task<ReadinessCheckResult[]> ExecuteChecksInParallelAsync(
        IReadOnlyList<IReadinessCheck> checks,
        TimeSpan perCheckTimeout,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (checks.Count == 0)
            return [];

        Task<ReadinessCheckResult>[] tasks = new Task<ReadinessCheckResult>[checks.Count];
        for (int i = 0; i < checks.Count; i++)
        {
            tasks[i] = ExecuteSingleCheckAsync(checks[i], perCheckTimeout, logger, cancellationToken);
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task<ReadinessCheckResult> ExecuteSingleCheckAsync(
        IReadinessCheck check,
        TimeSpan perCheckTimeout,
        ILogger logger,
        CancellationToken requestAborted)
    {
        string checkName = string.IsNullOrWhiteSpace(check.Name) ? check.GetType().Name : check.Name;
        using var timeoutCts = new CancellationTokenSource(perCheckTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, timeoutCts.Token);

        try
        {
            ReadinessCheckResult result = await check.CheckAsync(linkedCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result.Name))
                return result with { Name = checkName };

            return result;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            logger.LogWarning(
                "Readiness check '{CheckName}' timed out after {TimeoutMs}ms.",
                checkName,
                (int)perCheckTimeout.TotalMilliseconds);
            return ReadinessCheckResult.Unready(checkName, CheckTimedOutReason);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            return ReadinessCheckResult.Unready(checkName, CheckTimedOutReason);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Readiness check '{CheckName}' failed with an unhandled exception.",
                checkName);
            return ReadinessCheckResult.Unready(checkName, CheckFailedReason);
        }
    }
}

/// <summary>
/// DI and endpoint mapping helpers for split liveness (<c>/healthz/live</c>) and readiness (<c>/healthz/ready</c>) probes,
/// bridged onto standard ASP.NET Core <see cref="IHealthCheck"/> / <see cref="HealthCheckService"/>.
/// </summary>
public static class HostingReadinessExtensions
{
    public static IServiceCollection AddNpOnReadinessOptions(
        this IServiceCollection services,
        Action<NpOnReadinessOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<NpOnReadinessOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        return services;
    }

    public static IServiceCollection AddNpOnReadinessCheck<TCheck>(this IServiceCollection services)
        where TCheck : class, IReadinessCheck
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReadinessCheck, TCheck>());
        EnsureReadinessHealthCheckBridge(services);
        return services;
    }

    public static IServiceCollection AddNpOnReadinessCheck<TCheck>(
        this IServiceCollection services,
        Func<IServiceProvider, TCheck> factory)
        where TCheck : class, IReadinessCheck
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReadinessCheck, TCheck>(factory));
        EnsureReadinessHealthCheckBridge(services);
        return services;
    }

    public static IServiceCollection AddNpOnReadinessCheck(
        this IServiceCollection services,
        Func<IServiceProvider, IReadinessCheck> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        if (!services.Any(d => d.ServiceType == typeof(IReadinessCheck) &&
                               ReferenceEquals(d.ImplementationFactory, factory)))
        {
            services.AddSingleton(factory);
        }
        EnsureReadinessHealthCheckBridge(services);
        return services;
    }

    public static IEndpointRouteBuilder MapNpOnHealthEndpoints(
        this IEndpointRouteBuilder endpoints,
        string serviceName)
        => endpoints.MapNpOnHealthEndpoints(serviceName, perCheckTimeout: null);

    public static IEndpointRouteBuilder MapNpOnHealthEndpoints(
        this IEndpointRouteBuilder endpoints,
        string serviceName,
        TimeSpan? perCheckTimeout)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/healthz", () => Results.Ok(new { status = "healthy", service = serviceName }))
            .AllowAnonymous();

        endpoints.MapGet("/healthz/live", () => Results.Ok(new { status = "live", service = serviceName }))
            .AllowAnonymous();

        endpoints.MapGet("/healthz/ready", async (HttpContext httpContext) =>
        {
            IServiceProvider sp = httpContext.RequestServices;
            ILogger logger = sp.GetService<ILoggerFactory>()?.CreateLogger(nameof(NpOnReadinessHealthCheck))
                             ?? NullLogger.Instance;
            NpOnReadinessOptions? readinessOptions = sp.GetService<IOptions<NpOnReadinessOptions>>()?.Value;
            TimeSpan effectiveTimeout = NpOnReadinessHealthCheck.ResolvePerCheckTimeout(readinessOptions, perCheckTimeout);

            IReadinessCheck[] nponChecks = sp.GetServices<IReadinessCheck>().ToArray();
            HealthCheckService? healthCheckService = sp.GetService<HealthCheckService>();
            IOptions<HealthCheckServiceOptions>? hcOptions = sp.GetService<IOptions<HealthCheckServiceOptions>>();

            bool hasAdditionalStandardReadyChecks = healthCheckService is not null &&
                hcOptions?.Value.Registrations.Any(static r =>
                    !string.Equals(r.Name, NpOnReadinessHealthCheck.RegistrationName, StringComparison.OrdinalIgnoreCase) &&
                    r.Tags.Contains(NpOnReadinessHealthCheck.ReadyTag, StringComparer.OrdinalIgnoreCase)) == true;

            Task<ReadinessCheckResult[]> nponChecksTask = NpOnReadinessHealthCheck.ExecuteChecksInParallelAsync(
                nponChecks,
                effectiveTimeout,
                logger,
                httpContext.RequestAborted);

            Task<List<ReadinessCheckResult>> standardChecksTask = hasAdditionalStandardReadyChecks
                ? ExecuteStandardReadyHealthChecksAsync(
                    healthCheckService!,
                    effectiveTimeout,
                    logger,
                    httpContext.RequestAborted)
                : Task.FromResult(new List<ReadinessCheckResult>(0));

            await Task.WhenAll(nponChecksTask, standardChecksTask).ConfigureAwait(false);

            var results = new List<ReadinessCheckResult>(nponChecksTask.Result.Length + standardChecksTask.Result.Count);
            results.AddRange(nponChecksTask.Result);
            results.AddRange(standardChecksTask.Result);

            bool allReady = results.All(static r => r.IsReady);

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

    private static void EnsureReadinessHealthCheckBridge(IServiceCollection services)
    {
        services.AddOptions<NpOnReadinessOptions>()
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.TryAddSingleton<NpOnReadinessHealthCheck>();
        services.AddHealthChecks();
        services.PostConfigure<HealthCheckServiceOptions>(options =>
        {
            if (options.Registrations.Any(static r =>
                    string.Equals(r.Name, NpOnReadinessHealthCheck.RegistrationName, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            options.Registrations.Add(new HealthCheckRegistration(
                NpOnReadinessHealthCheck.RegistrationName,
                static sp => sp.GetRequiredService<NpOnReadinessHealthCheck>(),
                failureStatus: HealthStatus.Unhealthy,
                tags: [NpOnReadinessHealthCheck.ReadyTag]));
        });
    }

    private static async Task<List<ReadinessCheckResult>> ExecuteStandardReadyHealthChecksAsync(
        HealthCheckService healthCheckService,
        TimeSpan perCheckTimeout,
        ILogger logger,
        CancellationToken requestAborted)
    {
        using var timeoutCts = new CancellationTokenSource(perCheckTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, timeoutCts.Token);

        try
        {
            HealthReport report = await healthCheckService.CheckHealthAsync(
                static r => !string.Equals(r.Name, NpOnReadinessHealthCheck.RegistrationName, StringComparison.OrdinalIgnoreCase) &&
                            r.Tags.Contains(NpOnReadinessHealthCheck.ReadyTag, StringComparer.OrdinalIgnoreCase),
                linkedCts.Token).ConfigureAwait(false);

            var results = new List<ReadinessCheckResult>(report.Entries.Count);
            foreach (KeyValuePair<string, HealthReportEntry> entry in report.Entries)
            {
                if (entry.Value.Status == HealthStatus.Healthy)
                {
                    results.Add(ReadinessCheckResult.Ready(entry.Key, entry.Value.Description));
                }
                else if (entry.Value.Exception is not null)
                {
                    logger.LogError(
                        entry.Value.Exception,
                        "Standard IHealthCheck readiness probe '{CheckName}' failed with an exception.",
                        entry.Key);
                    results.Add(ReadinessCheckResult.Unready(entry.Key, NpOnReadinessHealthCheck.CheckFailedReason));
                }
                else
                {
                    results.Add(ReadinessCheckResult.Unready(
                        entry.Key,
                        string.IsNullOrWhiteSpace(entry.Value.Description) ? "unready" : entry.Value.Description));
                }
            }

            return results;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            logger.LogWarning(
                "Standard IHealthCheck readiness probes timed out after {TimeoutMs}ms.",
                (int)perCheckTimeout.TotalMilliseconds);
            return [ReadinessCheckResult.Unready("health_checks", NpOnReadinessHealthCheck.CheckTimedOutReason)];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Standard IHealthCheck readiness probes failed with an unhandled exception.");
            return [ReadinessCheckResult.Unready("health_checks", NpOnReadinessHealthCheck.CheckFailedReason)];
        }
    }
}
