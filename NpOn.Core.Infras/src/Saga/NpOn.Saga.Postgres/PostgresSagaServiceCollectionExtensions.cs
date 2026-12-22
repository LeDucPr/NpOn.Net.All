using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Common.Extensions.NpOn.Saga.Inbox;
using Common.Extensions.NpOn.Saga.Plugins;
using Common.Extensions.NpOn.Saga.Ports;
using NpOn.Data.Postgres;

namespace Common.Extensions.NpOn.Saga;

public sealed class SagaOutboxOptions
{
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for PostgreSQL Saga outbox, inbox, and delta audit.
/// </summary>
public sealed record PostgresSagaOptions : IValidatableObject
{
    public const string SectionName = "Saga:Postgres";

    public bool EnableOutbox { get; set; } = true;
    public bool EnableInbox { get; set; } = true;
    public bool EnableDeltaAudit { get; set; } = true;

    [Range(1, 100)]
    public int MaxRetryBeforeDeadLetter { get; set; } = 3;

    [Required]
    public string AuditTableName { get; set; } = "public.saga_entity_audit";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (EnableDeltaAudit && string.IsNullOrWhiteSpace(AuditTableName))
        {
            yield return new ValidationResult(
                "Saga:Postgres:AuditTableName is required when EnableDeltaAudit is true.",
                [nameof(AuditTableName)]);
        }
    }
}

/// <summary>
/// PostgreSQL plugin extensions on <see cref="ISagaPluginBuilder"/> and <see cref="IServiceCollection"/>.
/// </summary>
public static class PostgresSagaServiceCollectionExtensions
{
    public static IServiceCollection AddNpOnSagaPostgres(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<PostgresSagaOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
                sp.GetService<IConfiguration>()?.GetSection(PostgresSagaOptions.SectionName).Bind(opts))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterSagaPostgresCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaPostgres(
        this IServiceCollection services,
        string sectionName,
        Action<PostgresSagaOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<PostgresSagaOptions>()
            .BindConfiguration(sectionName);

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterSagaPostgresCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaPostgres(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = PostgresSagaOptions.SectionName,
        Action<PostgresSagaOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<PostgresSagaOptions>()
            .Bind(configuration.GetSection(sectionName));

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterSagaPostgresCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaPostgres(
        this IServiceCollection services,
        Action<PostgresSagaOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<PostgresSagaOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterSagaPostgresCore(services);
        return services;
    }

    private static void RegisterSagaPostgresCore(IServiceCollection services)
    {
        ISagaPluginBuilder builder = services.AddNpOnSaga();
        builder.UsePostgresOutbox();
        builder.UsePostgresInbox();
        builder.UsePostgresDeltaAudit();
    }

    /// <summary>
    /// Registers PostgreSQL Transactional Outbox storage, merge strategy, and options on <see cref="ISagaPluginBuilder"/>.
    /// </summary>
    public static ISagaPluginBuilder UsePostgresOutbox(
        this ISagaPluginBuilder builder,
        Action<SagaOutboxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new SagaOutboxOptions();
        configure?.Invoke(options);
        builder.Services.TryAddSingleton(options);

        builder.Services.AddOptions<PostgresSagaOptions>()
            .Configure(o => o.EnableOutbox = options.Enabled)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.Services.TryAddSingleton<ISagaPostgresMergeStrategy, PostgresSagaMergeStrategy>();
        builder.Services.TryAddSingleton<ISagaOutboxStore>(sp => new PostgresSagaOutboxStore(
            postgresFactory: sp.GetService<IPostgresFactoryWrapper>(),
            logger: sp.GetService<ILogger<PostgresSagaOutboxStore>>()));

        return builder;
    }

    public static ISagaPluginBuilder WithPostgreSqlOutbox(
        this ISagaPluginBuilder builder,
        Action<SagaOutboxOptions>? configure = null)
        => builder.UsePostgresOutbox(configure);

    /// <summary>
    /// Registers PostgreSQL Transactional Inbox store (<see cref="IPostgresSagaInboxStore"/> and <see cref="ISagaInboxStore"/>).
    /// </summary>
    public static ISagaPluginBuilder UsePostgresInbox(
        this ISagaPluginBuilder builder,
        Action<SagaInboxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new SagaInboxOptions();
        configure?.Invoke(options);
        builder.Services.TryAddSingleton(options);

        builder.Services.TryAddSingleton<PostgresSagaInboxStore>(sp => new PostgresSagaInboxStore(
            postgresFactory: sp.GetService<IPostgresFactoryWrapper>(),
            options: sp.GetRequiredService<SagaInboxOptions>(),
            logger: sp.GetService<ILogger<PostgresSagaInboxStore>>()));
        builder.Services.TryAddSingleton<IPostgresSagaInboxStore>(static sp => sp.GetRequiredService<PostgresSagaInboxStore>());
        builder.Services.TryAddSingleton<ISagaInboxStore>(static sp => sp.GetRequiredService<PostgresSagaInboxStore>());

        return builder;
    }

    public static ISagaPluginBuilder WithPostgreSqlInbox(
        this ISagaPluginBuilder builder,
        Action<SagaInboxOptions>? configure = null)
        => builder.UsePostgresInbox(configure);

    /// <summary>
    /// Registers PostgreSQL binary COPY delta audit sink (<see cref="PostgresSagaAuditSink"/>) and ensures
    /// <see cref="SagaAuditChannel"/> and <see cref="SagaAuditFlushWorker"/> are wired.
    /// </summary>
    public static ISagaPluginBuilder UsePostgresDeltaAudit(
        this ISagaPluginBuilder builder,
        Action<SagaAuditFlushOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.EnsureAuditFlushWorkerRegistered(configure);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaAuditSink, PostgresSagaAuditSink>(
            sp => new PostgresSagaAuditSink(
                postgresFactory: sp.GetService<IPostgresFactoryWrapper>(),
                options: sp.GetRequiredService<SagaAuditFlushOptions>())));

        return builder;
    }

    public static ISagaPluginBuilder WithDeltaAudit(
        this ISagaPluginBuilder builder,
        Action<SagaAuditFlushOptions>? configure = null)
        => builder.UsePostgresDeltaAudit(configure);
}
