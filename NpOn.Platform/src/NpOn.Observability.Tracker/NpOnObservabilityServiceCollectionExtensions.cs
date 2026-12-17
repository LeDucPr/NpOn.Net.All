using Common.Extensions.NpOn.Saga;
using Grpc.AspNetCore.Server;
using Grpc.Net.ClientFactory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Observability.Tracker.Extensions;
using NpOn.Observability.Tracker.Interceptors;
using NpOn.Observability.Tracker.Metrics;
using NpOn.Observability.Tracker.Options;
using NpOn.Observability.Tracker.Wal;

namespace NpOn.Observability.Tracker;

/// <summary>
/// Fluent builder for configuring NpOn observability and Tracker pipeline services.
/// </summary>
public interface INpOnTrackerBuilder
{
    IServiceCollection Services { get; }

    INpOnTrackerBuilder AddBatchShipper<TShipper>()
        where TShipper : class, ITrackerLogBatchShipper;
}

internal sealed class NpOnTrackerBuilder(IServiceCollection services) : INpOnTrackerBuilder
{
    public IServiceCollection Services { get; } = services;

    public INpOnTrackerBuilder AddBatchShipper<TShipper>()
        where TShipper : class, ITrackerLogBatchShipper
    {
        Services.TryAddTransient<ITrackerLogBatchShipper, TShipper>();
        return this;
    }
}

/// <summary>
/// Dependency injection extensions for the fire-and-forget 3-partition Tracker telemetry pipeline.
/// </summary>
public static class NpOnObservabilityServiceCollectionExtensions
{
    public static INpOnTrackerBuilder AddNpOnObservabilityTracker(
        this IServiceCollection services,
        Action<TrackerPipelineOptions>? configure = null)
    {
        return services.AddNpOnTracker(configuration: null, sectionName: TrackerPipelineOptions.SectionName, configure: configure);
    }

    public static INpOnTrackerBuilder AddNpOnTracker(
        this IServiceCollection services,
        Action<TrackerPipelineOptions>? configure = null)
    {
        return services.AddNpOnTracker(configuration: null, sectionName: TrackerPipelineOptions.SectionName, configure: configure);
    }

    public static INpOnTrackerBuilder AddNpOnTracker(
        this IServiceCollection services,
        IConfiguration? configuration,
        string sectionName = TrackerPipelineOptions.SectionName,
        Action<TrackerPipelineOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        OptionsBuilder<TrackerPipelineOptions> optionsBuilder = services.AddOptions<TrackerPipelineOptions>();
        if (configuration is not null)
        {
            optionsBuilder.Bind(configuration.GetSection(sectionName));
        }
        else if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            optionsBuilder.BindConfiguration(sectionName);
        }

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();

        services.AddLogging();
        services.TryAddSingleton<TrackerClientMetrics>();
        services.TryAddSingleton<ITelemetryFallbackSink, NdjsonWalFallbackSink>();
        services.TryAddSingleton<TrackerLogChannelPublisher>(sp => new TrackerLogChannelPublisher(
            metrics: sp.GetRequiredService<TrackerClientMetrics>()));
        services.TryAddSingleton<ITrackerLogPublisher>(sp => sp.GetRequiredService<TrackerLogChannelPublisher>());
        services.TryAddSingleton<ISagaTelemetryObserver, TrackerSagaTelemetryObserver>();
        services.AddHostedService<TrackerLogBackgroundFlusher>();

        services.TryAddSingleton<TrackerGrpcLoggingInterceptor>();
        services.PostConfigureAll<GrpcClientFactoryOptions>(clientOptions =>
        {
            string? boundTargetEndpoint = clientOptions.Address?.ToString();
            clientOptions.InterceptorRegistrations.Add(new global::Grpc.Net.ClientFactory.InterceptorRegistration(
                InterceptorScope.Client,
                sp =>
                {
                    TrackerGrpcLoggingInterceptor rootInterceptor = sp.GetRequiredService<TrackerGrpcLoggingInterceptor>();
                    return string.IsNullOrWhiteSpace(boundTargetEndpoint)
                        ? rootInterceptor
                        : rootInterceptor.ForOutboundTarget(boundTargetEndpoint);
                }));
        });
        services.Configure<GrpcServiceOptions>(grpcOptions =>
        {
            grpcOptions.Interceptors.Add<TrackerGrpcLoggingInterceptor>();
        });

        return new NpOnTrackerBuilder(services);
    }
}
