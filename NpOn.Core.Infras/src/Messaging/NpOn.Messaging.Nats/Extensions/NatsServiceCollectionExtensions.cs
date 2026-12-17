using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.NatsExtCm;
using Common.Infrastructures.NpOn.NatsExtCm.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Dependency injection and fluent builder extensions for NATS and JetStream messaging.
/// </summary>
public static class NatsServiceCollectionExtensions
{
    public static IServiceCollection AddNpOnNats(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<NatsOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
                sp.GetService<IConfiguration>()?.GetSection(NatsOptions.SectionName).Bind(opts))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterNatsCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnNats(
        this IServiceCollection services,
        string sectionName,
        Action<NatsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<NatsOptions>()
            .BindConfiguration(sectionName);

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterNatsCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnNats(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = NatsOptions.SectionName,
        Action<NatsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<NatsOptions>()
            .Bind(configuration.GetSection(sectionName));

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterNatsCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnNats(
        this IServiceCollection services,
        Action<NatsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<NatsOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterNatsCore(services);
        return services;
    }

    /// <summary>
    /// Registers NATS connection options, <see cref="NatsDriver"/>, and <see cref="NatsMessagingProducer"/> on the fluent messaging builder.
    /// </summary>
    public static INpOnMessagingBuilder AddNats(
        this INpOnMessagingBuilder builder,
        string? url = null,
        Action<NatsConnectOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddOptions<NatsOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
            {
                sp.GetService<IConfiguration>()?.GetSection(NatsOptions.SectionName).Bind(opts);
                if (!string.IsNullOrWhiteSpace(url))
                {
                    opts.Url = url;
                }
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        var connectOptions = new NatsConnectOptions();
        if (!string.IsNullOrWhiteSpace(url))
        {
            connectOptions.SetUrl(url);
        }

        configure?.Invoke(connectOptions);

        if (!string.IsNullOrWhiteSpace(url) || configure is not null)
        {
            builder.Services.TryAddSingleton(connectOptions);
        }

        RegisterNatsCore(builder.Services);
        return builder;
    }

    public static INpOnMessagingBuilder AddNats(
        this INpOnMessagingBuilder builder,
        Action<NatsConnectOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        return builder.AddNats(url: null, configure);
    }

    public static IServiceCollection AddNats(
        this IServiceCollection services,
        string? url = null,
        Action<NatsConnectOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddNpOnMessaging().AddNats(url, configure);
        return services;
    }

    public static IServiceCollection AddNats(
        this IServiceCollection services,
        Action<NatsConnectOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddNpOnMessaging().AddNats(configure);
        return services;
    }

    private static void RegisterNatsCore(IServiceCollection services)
    {
        services.TryAddSingleton(sp =>
        {
            NatsOptions opts = sp.GetRequiredService<IOptions<NatsOptions>>().Value;
            var connectOptions = new NatsConnectOptions()
                .SetUrl(opts.Url)
                .SetClientName(opts.ClientName)
                .SetTls(opts.UseTls)
                .SetReconnectPolicy(opts.MaxReconnectAttempts, opts.ReconnectWaitSeconds, opts.ConnectTimeoutSeconds);

            if (!string.IsNullOrWhiteSpace(opts.CredsFilePath))
                connectOptions.SetCredsFile(opts.CredsFilePath);
            else if (!string.IsNullOrWhiteSpace(opts.NKeySeed))
                connectOptions.SetNKey(opts.NKeyPublic ?? string.Empty, opts.NKeySeed);
            else if (!string.IsNullOrWhiteSpace(opts.Username))
                connectOptions.SetUserPassword(opts.Username, opts.Password ?? string.Empty);
            else if (!string.IsNullOrWhiteSpace(opts.Token))
                connectOptions.SetToken(opts.Token);

            return connectOptions;
        });

        services.TryAddSingleton(sp => new NatsDriver(sp.GetRequiredService<NatsConnectOptions>()));
        services.TryAddSingleton<IMessagingDriver>(sp => sp.GetRequiredService<NatsDriver>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingProducer, NatsMessagingProducer>());
    }
}
