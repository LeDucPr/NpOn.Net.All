using Common.Applications.ApplicationsExtensions.NpOn.CassandraAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.CassandraFactory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.Cassandra;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;CassandraOptions&gt;</c> DI extensions for Cassandra / ScyllaDB UDAL services.
    /// </summary>
    public static class NpOnCassandraServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnCassandra(
            this IServiceCollection services,
            string sectionName,
            Action<CassandraOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<CassandraOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            CassandraServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnCassandra(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = CassandraOptions.SectionName,
            Action<CassandraOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<CassandraOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            CassandraServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnCassandra(
            this IServiceCollection services,
            Action<CassandraOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<CassandraOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            CassandraServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnCassandra(
            this IServiceCollection services,
            string contactPoints,
            string? keyspace = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(contactPoints);

            return services.AddNpOnCassandra(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = contactPoints;
                opts.Keyspace = keyspace;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.CassandraAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering Cassandra / ScyllaDB UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class CassandraServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;

        /// <summary>
        /// Registers Cassandra / ScyllaDB UDAL services and <see cref="CassandraProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddCassandra(
            this IServiceCollection services,
            string? keyspace = null,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddCassandra(options =>
            {
                options.Keyspace = keyspace;
                options.ConnectionString = connectionString;
                options.ConnectionNumber = connectionNumber;
                options.PoolStore = poolStore;
            }, enforceAppToggleWhenNoConnectionString: true);
            return services;
        }

        /// <summary>
        /// Registers Cassandra / ScyllaDB UDAL services using <see cref="CassandraProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddCassandra(
            this IServiceCollection services,
            Action<CassandraProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddCassandra(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, CassandraProviderRegistration>());

            services.TryAddSingleton<ICassandraFactoryWrapper>(sp =>
            {
                CassandraOptions opts = sp.GetRequiredService<IOptions<CassandraOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                string resolvedConnection = opts.ConnectionString ?? string.Empty;
                string[] contactAddresses = opts.ContactAddresses is { Length: > 0 }
                    ? opts.ContactAddresses
                    : string.IsNullOrWhiteSpace(resolvedConnection)
                        ? Array.Empty<string>()
                        : resolvedConnection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                return new CassandraFactoryWrapper(
                    resolvedConnection,
                    opts.Keyspace ?? string.Empty,
                    contactAddresses,
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(
            IServiceCollection services,
            CassandraProviderOptions options,
            bool enforceAppToggleWhenNoConnectionString = true)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<CassandraOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(CassandraOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (enforceAppToggleWhenNoConnectionString &&
                             string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseCassandra);
                        if (!string.IsNullOrWhiteSpace(toggle) && !toggle.AsDefaultBool())
                        {
                            opts.Enabled = false;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(options.ConnectionString))
                    {
                        opts.ConnectionString = options.ConnectionString;
                    }
                    else if (string.IsNullOrWhiteSpace(opts.ConnectionString) && config is not null)
                    {
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.CassandraConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (!string.IsNullOrWhiteSpace(options.Keyspace))
                    {
                        opts.Keyspace = options.Keyspace;
                    }
                    else if (string.IsNullOrWhiteSpace(opts.Keyspace) && config is not null)
                    {
                        opts.Keyspace = config.ResolveConfigValue(EApplicationConfiguration.CassandraKeySpace);
                    }

                    if (options.ContactAddresses is { Length: > 0 })
                    {
                        opts.ContactAddresses = options.ContactAddresses;
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.CassandraConnectionNumber)
                                 ?? config["ConnectionNumber"],
                                 out int cfgNum) &&
                             cfgNum > 0)
                    {
                        opts.ConnectionNumber = cfgNum;
                    }

                    if (options.PoolStore is not null)
                    {
                        opts.PoolStore = options.PoolStore;
                    }

                    opts.IsUseCaching = options.IsUseCaching;
                })
                .ValidateDataAnnotations()
                .ValidateOnStart();

            RegisterInfrastructure(services);
        }
    }
}
