using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.MqttExtCm;
using Common.Infrastructures.NpOn.MqttExtCm.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Dependency injection and fluent builder extensions for MQTT 5.0 IoT messaging.
/// </summary>
public static class MqttServiceCollectionExtensions
{
    public static IServiceCollection AddNpOnMqtt(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<MqttOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
                sp.GetService<IConfiguration>()?.GetSection(MqttOptions.SectionName).Bind(opts))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterMqttCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnMqtt(
        this IServiceCollection services,
        string sectionName,
        Action<MqttOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<MqttOptions>()
            .BindConfiguration(sectionName);

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterMqttCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnMqtt(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = MqttOptions.SectionName,
        Action<MqttOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<MqttOptions>()
            .Bind(configuration.GetSection(sectionName));

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterMqttCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnMqtt(
        this IServiceCollection services,
        Action<MqttOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<MqttOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterMqttCore(services);
        return services;
    }

    /// <summary>
    /// Registers MQTT connection options, <see cref="MqttDriver"/>, and <see cref="MqttMessagingProducer"/> on the fluent messaging builder.
    /// </summary>
    public static INpOnMessagingBuilder AddMqtt(
        this INpOnMessagingBuilder builder,
        string? brokerHost = null,
        int brokerPort = 1883,
        Action<MqttConnectOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddOptions<MqttOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
            {
                sp.GetService<IConfiguration>()?.GetSection(MqttOptions.SectionName).Bind(opts);
                if (!string.IsNullOrWhiteSpace(brokerHost))
                {
                    opts.BrokerHost = brokerHost;
                    opts.BrokerPort = brokerPort;
                }
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        var connectOptions = new MqttConnectOptions();
        if (!string.IsNullOrWhiteSpace(brokerHost))
        {
            connectOptions.SetBroker(brokerHost, brokerPort);
        }

        configure?.Invoke(connectOptions);

        if (!string.IsNullOrWhiteSpace(brokerHost) || configure is not null)
        {
            builder.Services.TryAddSingleton(connectOptions);
        }

        RegisterMqttCore(builder.Services);
        return builder;
    }

    public static INpOnMessagingBuilder AddMqtt(
        this INpOnMessagingBuilder builder,
        Action<MqttConnectOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        return builder.AddMqtt(brokerHost: null, brokerPort: 1883, configure);
    }

    public static IServiceCollection AddMqtt(
        this IServiceCollection services,
        string? brokerHost = null,
        int brokerPort = 1883,
        Action<MqttConnectOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddNpOnMessaging().AddMqtt(brokerHost, brokerPort, configure);
        return services;
    }

    public static IServiceCollection AddMqtt(
        this IServiceCollection services,
        Action<MqttConnectOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddNpOnMessaging().AddMqtt(configure);
        return services;
    }

    private static void RegisterMqttCore(IServiceCollection services)
    {
        services.TryAddSingleton(sp =>
        {
            MqttOptions opts = sp.GetRequiredService<IOptions<MqttOptions>>().Value;
            var connectOptions = new MqttConnectOptions()
                .SetBroker(opts.BrokerHost, opts.BrokerPort)
                .SetSessionOptions(opts.CleanStart, opts.SessionExpiryIntervalSeconds, opts.KeepAliveSeconds)
                .SetProtocolVersion(opts.ProtocolVersion);

            if (!string.IsNullOrWhiteSpace(opts.ClientId))
                connectOptions.SetClientId(opts.ClientId);

            if (!string.IsNullOrWhiteSpace(opts.Username))
                connectOptions.SetCredentials(opts.Username, opts.Password);

            if (opts.UseMutualTls && !string.IsNullOrWhiteSpace(opts.ClientCertificatePath))
                connectOptions.SetMutualTls(opts.ClientCertificatePath, opts.ClientCertificatePassword, opts.CaCertificatePath);
            else if (opts.UseTls)
                connectOptions.SetTls(true, opts.CaCertificatePath);

            return connectOptions;
        });

        services.TryAddSingleton(sp => new MqttDriver(sp.GetRequiredService<MqttConnectOptions>()));
        services.TryAddSingleton<IMessagingDriver>(sp => sp.GetRequiredService<MqttDriver>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingProducer, MqttMessagingProducer>());
    }
}
