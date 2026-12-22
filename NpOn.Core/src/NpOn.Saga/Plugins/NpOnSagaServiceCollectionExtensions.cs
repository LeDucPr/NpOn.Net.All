using Common.Extensions.NpOn.CommonMode;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Common.Extensions.NpOn.Saga.Inbox;
using Common.Extensions.NpOn.Saga.Ports;
using Common.Extensions.NpOn.Saga.Runtime;

namespace Common.Extensions.NpOn.Saga.Plugins;

/// <summary>
/// Fluent DI builder returned by <see cref="NpOnSagaServiceCollectionExtensions.AddNpOnSaga"/>.
/// </summary>
public interface ISagaPluginBuilder
{
    IServiceCollection Services { get; }
}

internal sealed class SagaPluginBuilder(IServiceCollection services) : ISagaPluginBuilder
{
    public IServiceCollection Services { get; } = services;
}

internal sealed class SagaOutboxRelayOptionsValidator : IValidateOptions<SagaOutboxRelayOptions>
{
    public ValidateOptionsResult Validate(string? name, SagaOutboxRelayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        if (options.BatchSize <= 0)
        {
            (failures ??= []).Add("SagaOutboxRelayOptions.BatchSize must be greater than 0.");
        }

        if (options.PollIntervalMs <= 0)
        {
            (failures ??= []).Add("SagaOutboxRelayOptions.PollIntervalMs must be greater than 0.");
        }

        if (options.MaxRetryCount <= 0)
        {
            (failures ??= []).Add("SagaOutboxRelayOptions.MaxRetryCount must be greater than 0.");
        }

        if (options.StaleProcessingRecoverySeconds <= 0)
        {
            (failures ??= []).Add("SagaOutboxRelayOptions.StaleProcessingRecoverySeconds must be greater than 0.");
        }

        if (options.Enabled)
        {
            if (string.IsNullOrWhiteSpace(options.ExchangeName))
            {
                (failures ??= []).Add("SagaOutboxRelayOptions.ExchangeName is required when the outbox relay is enabled.");
            }

            if (string.IsNullOrWhiteSpace(options.DeadLetterExchangeName))
            {
                (failures ??= []).Add("SagaOutboxRelayOptions.DeadLetterExchangeName is required when the outbox relay is enabled.");
            }

            if (string.IsNullOrWhiteSpace(options.DeadLetterQueueName))
            {
                (failures ??= []).Add("SagaOutboxRelayOptions.DeadLetterQueueName is required when the outbox relay is enabled.");
            }

            if (string.IsNullOrWhiteSpace(options.DeadLetterRoutingKey))
            {
                (failures ??= []).Add("SagaOutboxRelayOptions.DeadLetterRoutingKey is required when the outbox relay is enabled.");
            }
        }

        return failures is { Count: > 0 }
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}

internal sealed class SagaAuditFlushOptionsValidator : IValidateOptions<SagaAuditFlushOptions>
{
    public ValidateOptionsResult Validate(string? name, SagaAuditFlushOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        if (options.FlushIntervalMs <= 0)
        {
            (failures ??= []).Add("SagaAuditFlushOptions.FlushIntervalMs must be greater than 0.");
        }

        if (options.MaxBatchSize <= 0)
        {
            (failures ??= []).Add("SagaAuditFlushOptions.MaxBatchSize must be greater than 0.");
        }

        ValidateSqlIdentifier(options.AuditTableName, nameof(SagaAuditFlushOptions.AuditTableName), ref failures);
        ValidateSqlIdentifier(options.ClickHouseAuditTableName, nameof(SagaAuditFlushOptions.ClickHouseAuditTableName), ref failures);

        return failures is { Count: > 0 }
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }

    private static void ValidateSqlIdentifier(string? identifier, string propertyName, ref List<string>? failures)
    {
        try
        {
            SqlIdentifierValidator.EnsureValidQualifiedIdentifier(identifier, propertyName);
        }
        catch (ArgumentException ex)
        {
            (failures ??= []).Add(ex.Message);
        }
    }
}

/// <summary>
/// Core DI registration entry points for <c>NpOn.Saga</c>.
/// Provider-specific extensions (<c>UsePostgresOutbox</c>, <c>UseClickHouseBinaryAudit</c>, <c>UseResilientRabbitMq</c>)
/// live in <c>NpOn.Saga.Postgres</c>, <c>NpOn.Saga.ClickHouse</c>, and <c>NpOn.Saga.RabbitMq</c>.
/// </summary>
public static class NpOnSagaServiceCollectionExtensions
{
    /// <summary>
    /// Registers core Saga OCC, runtime context, and fluent plugin infrastructure.
    /// </summary>
    public static ISagaPluginBuilder AddNpOnSaga(
        this IServiceCollection services,
        Action<NpOnSagaCoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var coreOptions = new NpOnSagaCoreOptions();
        configure?.Invoke(coreOptions);

        services.TryAddSingleton(coreOptions);
        services.TryAddSingleton<SagaOptimisticConcurrencyExecutor>();
        services.TryAddSingleton<ISagaRuntimeContext>(sp => new SagaRuntimeContext(
            executor: sp.GetRequiredService<SagaOptimisticConcurrencyExecutor>(),
            auditChannel: sp.GetService<SagaAuditChannel>(),
            loggerFactory: sp.GetService<ILoggerFactory>(),
            fieldPlugins: sp.GetServices<ISagaFieldPlugin>(),
            coreOptions: sp.GetRequiredService<NpOnSagaCoreOptions>(),
            telemetryObserver: sp.GetService<ISagaTelemetryObserver>(),
            postgresMergeStrategy: sp.GetService<ISagaPostgresMergeStrategy>()));
        services.TryAddSingleton<ISagaRuntimeAccessor, SagaRuntimeAccessor>();

        return new SagaPluginBuilder(services);
    }

    /// <summary>
    /// Registers a custom <see cref="ISagaFieldPlugin"/> transformer for Audit and Outbox delta payloads.
    /// </summary>
    public static ISagaPluginBuilder WithFieldPlugin<TPlugin>(this ISagaPluginBuilder builder)
        where TPlugin : class, ISagaFieldPlugin
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaFieldPlugin, TPlugin>());
        return builder;
    }

    /// <summary>
    /// Shared idempotent registration helper used by audit sink packages (<c>NpOn.Saga.Postgres</c>, <c>NpOn.Saga.ClickHouse</c>)
    /// to wire <see cref="SagaAuditChannel"/>, <see cref="SagaAuditFlushOptions"/> (via standard <see cref="IOptions{TOptions}"/>
    /// + <see cref="IValidateOptions{TOptions}"/> + <c>ValidateOnStart()</c>), and <see cref="SagaAuditFlushWorker"/> once.
    /// </summary>
    public static SagaAuditFlushOptions EnsureAuditFlushWorkerRegistered(
        this ISagaPluginBuilder builder,
        Action<SagaAuditFlushOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.TryAddSingleton(static sp =>
        {
            int capacity = sp.GetService<NpOnSagaCoreOptions>()?.OutboxChannelCapacity ?? 50_000;
            return new SagaAuditChannel(capacity);
        });

        OptionsBuilder<SagaAuditFlushOptions> optionsBuilder = builder.Services
            .AddOptions<SagaAuditFlushOptions>();

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<SagaAuditFlushOptions>, SagaAuditFlushOptionsValidator>());
        optionsBuilder.ValidateOnStart();

        builder.Services.TryAddSingleton(
            static sp => sp.GetRequiredService<IOptions<SagaAuditFlushOptions>>().Value);

        builder.Services.TryAddSingleton(static sp => new SagaAuditFlushWorker(
            auditChannel: sp.GetRequiredService<SagaAuditChannel>(),
            sinks: sp.GetServices<ISagaAuditSink>(),
            options: sp.GetRequiredService<IOptions<SagaAuditFlushOptions>>().Value,
            logger: sp.GetService<ILogger<SagaAuditFlushWorker>>(),
            telemetryObserver: sp.GetService<ISagaTelemetryObserver>()));

        if (!IsHostedServiceRegistered<SagaAuditFlushWorker>(builder.Services))
        {
            builder.Services.AddHostedService(static sp => sp.GetRequiredService<SagaAuditFlushWorker>());
        }

        // Detached compatibility placeholder for 3.0.x signature preservation; configure runs
        // strictly inside OptionsFactory<SagaAuditFlushOptions> (once per built ServiceProvider).
        return new SagaAuditFlushOptions();
    }

    /// <summary>
    /// Shared idempotent registration helper for <see cref="SagaOutboxRelayWorker"/> using the standard
    /// <see cref="IOptions{TOptions}"/>, <see cref="IValidateOptions{TOptions}"/>, and <c>ValidateOnStart()</c> pipeline.
    /// </summary>
    public static SagaOutboxRelayOptions EnsureOutboxRelayWorkerRegistered(
        this ISagaPluginBuilder builder,
        Action<SagaOutboxRelayOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        OptionsBuilder<SagaOutboxRelayOptions> optionsBuilder = builder.Services
            .AddOptions<SagaOutboxRelayOptions>();

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<SagaOutboxRelayOptions>, SagaOutboxRelayOptionsValidator>());
        optionsBuilder.ValidateOnStart();

        builder.Services.TryAddSingleton(
            static sp => sp.GetRequiredService<IOptions<SagaOutboxRelayOptions>>().Value);

        builder.Services.TryAddSingleton(static sp => new SagaOutboxRelayWorker(
            outboxStore: sp.GetService<ISagaOutboxStore>(),
            transport: sp.GetService<ISagaOutboxTransport>(),
            options: sp.GetRequiredService<IOptions<SagaOutboxRelayOptions>>().Value,
            logger: sp.GetService<ILogger<SagaOutboxRelayWorker>>(),
            telemetryObserver: sp.GetService<ISagaTelemetryObserver>()));

        if (!IsHostedServiceRegistered<SagaOutboxRelayWorker>(builder.Services))
        {
            builder.Services.AddHostedService(static sp => sp.GetRequiredService<SagaOutboxRelayWorker>());
        }

        // Detached compatibility placeholder for 3.0.x signature preservation; configure runs
        // strictly inside OptionsFactory<SagaOutboxRelayOptions> (once per built ServiceProvider).
        return new SagaOutboxRelayOptions();
    }

    private static bool IsHostedServiceRegistered<TWorker>(IServiceCollection services)
        where TWorker : class, IHostedService
    {
        for (int i = 0; i < services.Count; i++)
        {
            var d = services[i];
            if (d.ServiceType != typeof(IHostedService))
                continue;

            if (d.ImplementationType == typeof(TWorker) ||
                d.ImplementationInstance is TWorker ||
                d.ImplementationFactory?.Method.ReturnType == typeof(TWorker))
            {
                return true;
            }
        }
        return false;
    }
}
