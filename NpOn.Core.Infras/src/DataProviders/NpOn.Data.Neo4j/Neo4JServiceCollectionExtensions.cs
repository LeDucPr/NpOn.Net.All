using Common.Applications.ApplicationsExtensions.NpOn.Neo4jAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.Neo4jDbFactory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.Neo4j;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;Neo4jOptions&gt;</c> DI extensions for Neo4j UDAL services.
    /// </summary>
    public static class NpOnNeo4jServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnNeo4j(
            this IServiceCollection services,
            string sectionName,
            Action<Neo4jOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<Neo4jOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Neo4JServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnNeo4j(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = Neo4jOptions.SectionName,
            Action<Neo4jOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<Neo4jOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            Neo4JServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnNeo4j(
            this IServiceCollection services,
            Action<Neo4jOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<Neo4jOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Neo4JServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnNeo4j(
            this IServiceCollection services,
            string boltUri,
            string databaseName = "neo4j",
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(boltUri);

            return services.AddNpOnNeo4j(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = boltUri;
                opts.DatabaseName = databaseName;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.Neo4jAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering Neo4j UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class Neo4JServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;

        /// <summary>
        /// Registers Neo4j UDAL services and <see cref="Neo4jProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddNeo4J(
            this IServiceCollection services,
            string? connectionString = null,
            string? databaseName = null,
            int? connectionNumber = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddNeo4j(options =>
            {
                options.ConnectionString = connectionString;
                options.DatabaseName = databaseName;
                options.ConnectionNumber = connectionNumber;
            }, enforceAppToggleWhenNoConnectionString: true);
            return services;
        }

        /// <summary>
        /// Registers Neo4j UDAL services and <see cref="Neo4jProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddNeo4j(
            this IServiceCollection services,
            string? connectionString = null,
            string? databaseName = null,
            int? connectionNumber = null)
        {
            return services.AddNeo4J(connectionString, databaseName, connectionNumber);
        }

        /// <summary>
        /// Registers Neo4j UDAL services using <see cref="Neo4jProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddNeo4j(
            this IServiceCollection services,
            Action<Neo4jProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddNeo4j(configure);
            return services;
        }

        /// <summary>
        /// Compatibility alias for <see cref="AddNeo4j(IServiceCollection, Action{Neo4jProviderOptions})"/>.
        /// </summary>
        public static IServiceCollection AddNeo4J(
            this IServiceCollection services,
            Action<Neo4jProviderOptions> configure)
        {
            return services.AddNeo4j(configure);
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, Neo4jProviderRegistration>());

            services.TryAddSingleton<INeo4JFactoryWrapper>(sp =>
            {
                Neo4jOptions opts = sp.GetRequiredService<IOptions<Neo4jOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                _ = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new Neo4JFactoryWrapper(
                    openConnectString: opts.ConnectionString ?? string.Empty,
                    databaseName: string.IsNullOrWhiteSpace(opts.DatabaseName) ? "neo4j" : opts.DatabaseName,
                    connectionNumber: finalConnectionNumber,
                    isUseCaching: opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(
            IServiceCollection services,
            Neo4jProviderOptions options,
            bool enforceAppToggleWhenNoConnectionString = true)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<Neo4jOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(Neo4jOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (enforceAppToggleWhenNoConnectionString &&
                             string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseNeo4j);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.Neo4jConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (!string.IsNullOrWhiteSpace(options.DatabaseName))
                    {
                        opts.DatabaseName = options.DatabaseName;
                    }
                    else if (config is not null)
                    {
                        string? cfgDb = config.ResolveConfigValue(EApplicationConfiguration.Neo4jDatabaseName);
                        if (!string.IsNullOrWhiteSpace(cfgDb))
                        {
                            opts.DatabaseName = cfgDb;
                        }
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.Neo4jConnectionNumber)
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
