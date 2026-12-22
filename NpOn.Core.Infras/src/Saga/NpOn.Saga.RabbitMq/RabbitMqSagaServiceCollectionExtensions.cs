using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.NpOn.RabbitMqExtMs;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Common.Extensions.NpOn.Saga.Inbox;
using Common.Extensions.NpOn.Saga.Plugins;
using Common.Extensions.NpOn.Saga.Ports;

namespace Common.Extensions.NpOn.Saga;

public sealed class RabbitMqResilienceOptions
{
    public int ConnectTimeoutMs { get; set; } = 1_500;
    public int TeardownTimeoutMs { get; set; } = 500;
    public string? ConnectionString { get; set; }
    public string? ExchangeName { get; set; }
}

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for RabbitMQ Saga outbox transport and relay.
/// </summary>
public sealed record RabbitMqSagaOptions : IValidatableObject
{
    public const string SectionName = "Saga:RabbitMq";

    public bool Enabled { get; set; } = true;

    [Range(100, 60_000)]
    public int ConnectTimeoutMs { get; set; } = 1_500;

    [Range(100, 60_000)]
    public int TeardownTimeoutMs { get; set; } = 500;

    public string ConnectionString { get; set; } = "amqp://guest:guest@localhost:5672/";

    public string ExchangeName { get; set; } = "npon.saga.events";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Saga:RabbitMq:ConnectionString is required when RabbitMQ Saga is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}

/// <summary>
/// RabbitMQ broker and outbox relay plugin extensions on <see cref="ISagaPluginBuilder"/> and <see cref="IServiceCollection"/>.
/// </summary>
public static class RabbitMqSagaServiceCollectionExtensions
{
    public static IServiceCollection AddNpOnSagaRabbitMq(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<RabbitMqSagaOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
                sp.GetService<IConfiguration>()?.GetSection(RabbitMqSagaOptions.SectionName).Bind(opts))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterSagaRabbitMqCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaRabbitMq(
        this IServiceCollection services,
        string sectionName,
        Action<RabbitMqSagaOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<RabbitMqSagaOptions>()
            .BindConfiguration(sectionName);

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterSagaRabbitMqCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaRabbitMq(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = RabbitMqSagaOptions.SectionName,
        Action<RabbitMqSagaOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<RabbitMqSagaOptions>()
            .Bind(configuration.GetSection(sectionName));

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterSagaRabbitMqCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaRabbitMq(
        this IServiceCollection services,
        Action<RabbitMqSagaOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<RabbitMqSagaOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterSagaRabbitMqCore(services);
        return services;
    }

    private static void RegisterSagaRabbitMqCore(IServiceCollection services)
    {
        ISagaPluginBuilder builder = services.AddNpOnSaga();

        builder.Services.TryAddSingleton(sp =>
        {
            RabbitMqSagaOptions opts = sp.GetRequiredService<IOptions<RabbitMqSagaOptions>>().Value;
            return new RabbitMqResilienceOptions
            {
                ConnectTimeoutMs = opts.ConnectTimeoutMs,
                TeardownTimeoutMs = opts.TeardownTimeoutMs,
                ConnectionString = opts.ConnectionString,
                ExchangeName = opts.ExchangeName
            };
        });

        builder.Services.TryAddSingleton<IRabbitMqConnection>(sp =>
        {
            RabbitMqSagaOptions sagaOpts = sp.GetRequiredService<IOptions<RabbitMqSagaOptions>>().Value;
            RabbitMqOptions? msgOpts = sp.GetService<IOptions<RabbitMqOptions>>()?.Value;

            string connStr = !string.IsNullOrWhiteSpace(sagaOpts.ConnectionString)
                ? sagaOpts.ConnectionString
                : msgOpts?.ConnectionString ?? "amqp://guest:guest@localhost:5672/";
            string exchange = !string.IsNullOrWhiteSpace(sagaOpts.ExchangeName)
                ? sagaOpts.ExchangeName
                : msgOpts?.ExchangeName ?? "npon.saga.events";

            return new RabbitMqConnection(connStr, exchange, sp.GetService<ILogger<RabbitMqConnection>>());
        });

        builder.Services.TryAddSingleton<ISagaDeliveryContextAccessor, RabbitMqSagaDeliveryContextAccessor>();
        builder.Services.TryAddSingleton<ISagaOutboxTransport>(sp =>
            new RabbitMqSagaOutboxTransport(sp.GetService<IRabbitMqConnection>()));

        builder.EnsureOutboxRelayWorkerRegistered();
    }

    /// <summary>
    /// Registers resilient <see cref="IRabbitMqConnection"/>, <see cref="ISagaOutboxTransport"/>,
    /// and <see cref="ISagaDeliveryContextAccessor"/> on <see cref="ISagaPluginBuilder"/>.
    /// </summary>
    public static ISagaPluginBuilder UseResilientRabbitMq(
        this ISagaPluginBuilder builder,
        Action<RabbitMqResilienceOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var legacyOptions = new RabbitMqResilienceOptions();
        configure?.Invoke(legacyOptions);
        builder.Services.TryAddSingleton(legacyOptions);

        builder.Services.AddOptions<RabbitMqSagaOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
            {
                IConfiguration? config = sp.GetService<IConfiguration>();
                config?.GetSection(RabbitMqSagaOptions.SectionName).Bind(opts);

                opts.ConnectTimeoutMs = legacyOptions.ConnectTimeoutMs;
                opts.TeardownTimeoutMs = legacyOptions.TeardownTimeoutMs;

                if (!string.IsNullOrWhiteSpace(legacyOptions.ConnectionString))
                {
                    opts.ConnectionString = legacyOptions.ConnectionString;
                }
                else if (config is not null)
                {
                    string? cfgConn = config.ResolveConfigValue(EApplicationConfiguration.RabbitMqConnection);
                    if (!string.IsNullOrWhiteSpace(cfgConn))
                        opts.ConnectionString = cfgConn;
                }

                if (!string.IsNullOrWhiteSpace(legacyOptions.ExchangeName))
                {
                    opts.ExchangeName = legacyOptions.ExchangeName;
                }
                else if (config is not null)
                {
                    string? cfgEx = config.ResolveConfigValue(EApplicationConfiguration.RabbitMqExchangeName);
                    if (!string.IsNullOrWhiteSpace(cfgEx))
                        opts.ExchangeName = cfgEx;
                }
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // Coexists cleanly with AddRabbitMq() via TryAddSingleton.
        builder.Services.TryAddSingleton<IRabbitMqConnection>(sp =>
        {
            RabbitMqSagaOptions opts = sp.GetRequiredService<IOptions<RabbitMqSagaOptions>>().Value;
            return new RabbitMqConnection(
                opts.ConnectionString,
                opts.ExchangeName,
                sp.GetService<ILogger<RabbitMqConnection>>());
        });

        builder.Services.TryAddSingleton<ISagaDeliveryContextAccessor, RabbitMqSagaDeliveryContextAccessor>();
        builder.Services.TryAddSingleton<ISagaOutboxTransport>(sp =>
            new RabbitMqSagaOutboxTransport(sp.GetService<IRabbitMqConnection>()));

        return builder;
    }

    public static ISagaPluginBuilder WithResilientRabbitMq(
        this ISagaPluginBuilder builder,
        Action<RabbitMqResilienceOptions>? configure = null)
        => builder.UseResilientRabbitMq(configure);

    /// <summary>
    /// Registers <see cref="SagaOutboxRelayOptions"/>, <see cref="ISagaOutboxTransport"/> (if absent),
    /// and the <see cref="SagaOutboxRelayWorker"/> hosted service.
    /// </summary>
    public static ISagaPluginBuilder UseRabbitMqOutboxRelay(
        this ISagaPluginBuilder builder,
        Action<SagaOutboxRelayOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.TryAddSingleton<ISagaDeliveryContextAccessor, RabbitMqSagaDeliveryContextAccessor>();
        builder.Services.TryAddSingleton<ISagaOutboxTransport>(sp =>
            new RabbitMqSagaOutboxTransport(sp.GetService<IRabbitMqConnection>()));

        builder.EnsureOutboxRelayWorkerRegistered(configure);
        return builder;
    }

    public static ISagaPluginBuilder WithSagaOutboxRelay(
        this ISagaPluginBuilder builder,
        Action<SagaOutboxRelayOptions>? configure = null)
        => builder.UseRabbitMqOutboxRelay(configure);
}
