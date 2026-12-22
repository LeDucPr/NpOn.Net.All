using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga.Reconciliation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Common.Extensions.NpOn.Saga.Plugins;
using Common.Extensions.NpOn.Saga.Ports;
using NpOn.Data.ClickHouse;

namespace Common.Extensions.NpOn.Saga;

public sealed class ClickHouseArchivalOptions
{
    public bool FailOpen { get; set; } = true;
    public string AuditTableName { get; set; } = "saga_entity_audit";
}

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for ClickHouse Saga archival.
/// </summary>
public sealed record ClickHouseSagaOptions : IValidatableObject
{
    public const string SectionName = "Saga:ClickHouse";

    public bool Enabled { get; set; } = true;
    public bool FailOpen { get; set; } = true;

    [Required]
    public string AuditTableName { get; set; } = "saga_entity_audit";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled)
        {
            SqlIdentifierValidator.EnsureValidQualifiedIdentifier(
                AuditTableName,
                nameof(AuditTableName));
        }

        yield break;
    }
}

/// <summary>
/// ClickHouse OLAP archival and reconciliation plugin extensions on <see cref="ISagaPluginBuilder"/> and <see cref="IServiceCollection"/>.
/// </summary>
public static class ClickHouseSagaServiceCollectionExtensions
{
    public static IServiceCollection AddNpOnSagaClickHouse(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<ClickHouseSagaOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
                sp.GetService<IConfiguration>()?.GetSection(ClickHouseSagaOptions.SectionName).Bind(opts))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterSagaClickHouseCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaClickHouse(
        this IServiceCollection services,
        string sectionName,
        Action<ClickHouseSagaOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<ClickHouseSagaOptions>()
            .BindConfiguration(sectionName);

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterSagaClickHouseCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaClickHouse(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = ClickHouseSagaOptions.SectionName,
        Action<ClickHouseSagaOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var optionsBuilder = services.AddOptions<ClickHouseSagaOptions>()
            .Bind(configuration.GetSection(sectionName));

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
        RegisterSagaClickHouseCore(services);
        return services;
    }

    public static IServiceCollection AddNpOnSagaClickHouse(
        this IServiceCollection services,
        Action<ClickHouseSagaOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<ClickHouseSagaOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        RegisterSagaClickHouseCore(services);
        return services;
    }

    private static void RegisterSagaClickHouseCore(IServiceCollection services)
    {
        ISagaPluginBuilder builder = services.AddNpOnSaga();
        builder.EnsureAuditFlushWorkerRegistered(flush =>
        {
            flush.EnableClickHouseArchival = true;
        });

        builder.Services.TryAddSingleton(sp =>
        {
            ClickHouseSagaOptions opts = sp.GetRequiredService<IOptions<ClickHouseSagaOptions>>().Value;
            return new ClickHouseArchivalOptions
            {
                FailOpen = opts.FailOpen,
                AuditTableName = opts.AuditTableName
            };
        });

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaAuditSink, ClickHouseSagaAuditSink>(
            sp =>
            {
                ClickHouseSagaOptions chOpts = sp.GetRequiredService<IOptions<ClickHouseSagaOptions>>().Value;
                SagaAuditFlushOptions flushOpts = sp.GetRequiredService<SagaAuditFlushOptions>();
                flushOpts.EnableClickHouseArchival = chOpts.Enabled;
                flushOpts.ClickHouseFailOpen = chOpts.FailOpen;
                flushOpts.ClickHouseAuditTableName = chOpts.AuditTableName;
                return new ClickHouseSagaAuditSink(
                    clickHouseFactory: sp.GetService<IClickHouseFactoryWrapper>(),
                    options: flushOpts);
            }));

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaSnapshotDialectProvider, ClickHouseSnapshotDialectProvider>());
    }

    /// <summary>
    /// Registers ClickHouse binary audit archival (<see cref="ClickHouseSagaAuditSink"/>),
    /// <see cref="ClickHouseSnapshotDialectProvider"/>, and ensures <see cref="SagaAuditChannel"/>
    /// and <see cref="SagaAuditFlushWorker"/> are registered.
    /// </summary>
    public static ISagaPluginBuilder UseClickHouseBinaryAudit(
        this ISagaPluginBuilder builder,
        Action<ClickHouseArchivalOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new ClickHouseArchivalOptions();
        configure?.Invoke(options);
        SqlIdentifierValidator.EnsureValidQualifiedIdentifier(
            options.AuditTableName,
            nameof(ClickHouseArchivalOptions.AuditTableName));
        builder.Services.TryAddSingleton(options);

        builder.Services.AddOptions<ClickHouseSagaOptions>()
            .Configure(o =>
            {
                o.FailOpen = options.FailOpen;
                o.AuditTableName = options.AuditTableName;
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.EnsureAuditFlushWorkerRegistered(flush =>
        {
            flush.EnableClickHouseArchival = true;
            flush.ClickHouseFailOpen = options.FailOpen;
            flush.ClickHouseAuditTableName = options.AuditTableName;
        });

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaAuditSink, ClickHouseSagaAuditSink>(
            sp => new ClickHouseSagaAuditSink(
                clickHouseFactory: sp.GetService<IClickHouseFactoryWrapper>(),
                options: sp.GetRequiredService<SagaAuditFlushOptions>())));

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISagaSnapshotDialectProvider, ClickHouseSnapshotDialectProvider>());

        return builder;
    }

    public static ISagaPluginBuilder WithClickHouseAuditArchival(
        this ISagaPluginBuilder builder,
        Action<ClickHouseArchivalOptions>? configure = null)
        => builder.UseClickHouseBinaryAudit(configure);
}
