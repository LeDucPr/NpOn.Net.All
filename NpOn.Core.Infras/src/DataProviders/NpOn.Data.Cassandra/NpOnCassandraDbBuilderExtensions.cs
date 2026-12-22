using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using NpOn.Data.Cassandra;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Fluent <see cref="INpOnDbBuilder"/> registration extensions for Cassandra and ScyllaDB.
/// </summary>
public static class NpOnCassandraDbBuilderExtensions
{
    /// <summary>
    /// Registers the Cassandra / ScyllaDB UDAL provider and <see cref="ICassandraFactoryWrapper"/> on <paramref name="builder"/>.
    /// </summary>
    public static INpOnDbBuilder AddCassandra(
        this INpOnDbBuilder builder,
        string? connectionString = null,
        int? connectionNumber = null,
        IObjectPoolStore? poolStore = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        CassandraServiceCollectionExtensions.RegisterCore(
            builder.Services,
            new CassandraProviderOptions
            {
                ConnectionString = connectionString,
                ConnectionNumber = connectionNumber,
                PoolStore = poolStore
            });
        return builder;
    }

    /// <summary>
    /// Registers the Cassandra / ScyllaDB UDAL provider with an explicit keyspace and connection string.
    /// </summary>
    public static INpOnDbBuilder AddCassandra(
        this INpOnDbBuilder builder,
        string keyspace,
        string connectionString,
        int? connectionNumber = null,
        IObjectPoolStore? poolStore = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        CassandraServiceCollectionExtensions.RegisterCore(
            builder.Services,
            new CassandraProviderOptions
            {
                Keyspace = keyspace,
                ConnectionString = connectionString,
                ConnectionNumber = connectionNumber,
                PoolStore = poolStore
            });
        return builder;
    }

    /// <summary>
    /// Registers the Cassandra / ScyllaDB UDAL provider using explicit options.
    /// </summary>
    public static INpOnDbBuilder AddCassandra(
        this INpOnDbBuilder builder,
        Action<CassandraProviderOptions> configure)
    {
        return builder.AddCassandra(configure, enforceAppToggleWhenNoConnectionString: false);
    }

    internal static INpOnDbBuilder AddCassandra(
        this INpOnDbBuilder builder,
        Action<CassandraProviderOptions> configure,
        bool enforceAppToggleWhenNoConnectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new CassandraProviderOptions();
        configure(options);
        CassandraServiceCollectionExtensions.RegisterCore(
            builder.Services,
            options,
            enforceAppToggleWhenNoConnectionString);
        return builder;
    }
}
