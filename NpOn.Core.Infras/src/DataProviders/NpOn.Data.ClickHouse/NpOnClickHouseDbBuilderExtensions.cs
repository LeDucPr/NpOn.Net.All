using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.BaseDbFactory.ReadReplicas;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Microsoft.Extensions.Configuration;
using NpOn.Data.ClickHouse;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Fluent <see cref="INpOnDbBuilder"/> registration extensions for ClickHouse.
/// </summary>
public static class NpOnClickHouseDbBuilderExtensions
{
    /// <summary>
    /// Registers the ClickHouse UDAL provider and <see cref="IClickHouseFactoryWrapper"/> on <paramref name="builder"/>.
    /// </summary>
    public static INpOnDbBuilder AddClickHouse(
        this INpOnDbBuilder builder,
        string? connectionString = null,
        int? connectionNumber = null,
        IObjectPoolStore? poolStore = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        NpOn.Data.ClickHouse.ClickHouseServiceCollectionExtensions.RegisterCore(
            builder.Services,
            new ClickHouseProviderOptions
            {
                ConnectionString = connectionString,
                ConnectionNumber = connectionNumber,
                PoolStore = poolStore
            });
        return builder;
    }

    /// <summary>
    /// Registers the ClickHouse UDAL provider using explicit options.
    /// </summary>
    public static INpOnDbBuilder AddClickHouse(
        this INpOnDbBuilder builder,
        Action<ClickHouseProviderOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new ClickHouseProviderOptions();
        configure(options);
        NpOn.Data.ClickHouse.ClickHouseServiceCollectionExtensions.RegisterCore(
            builder.Services,
            options,
            enforceAppToggleWhenNoConnectionString: false);
        return builder;
    }

    /// <summary>
    /// Attaches one or more ClickHouse Read Replica HTTP endpoints to an already-registered
    /// <see cref="IClickHouseFactoryWrapper"/>.
    /// </summary>
    public static INpOnDbBuilder AddClickHouseReadReplicas(
        this INpOnDbBuilder builder,
        Action<DbReadReplicaOptions>? configure = null,
        IObjectPoolStore? poolStore = null,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddClickHouseReadReplicas(configure, poolStore, configuration);
        return builder;
    }
}
