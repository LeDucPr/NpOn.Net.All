using Common.Applications.ApplicationsExtensions.NpOn.PostgresAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.BaseDbFactory.ReadReplicas;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory.FactoryResults;
using Common.Infrastructures.NpOn.PostgresExtCm.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.Postgres;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;PostgresOptions&gt;</c> DI extensions for PostgreSQL UDAL services.
    /// </summary>
    public static class NpOnPostgresServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnPostgres(
            this IServiceCollection services,
            string sectionName,
            Action<PostgresOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<PostgresOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            PostgresServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnPostgres(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = PostgresOptions.SectionName,
            Action<PostgresOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<PostgresOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            PostgresServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnPostgres(
            this IServiceCollection services,
            Action<PostgresOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<PostgresOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            PostgresServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnPostgres(
            this IServiceCollection services,
            string connectionString,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return services.AddNpOnPostgres(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = connectionString;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.PostgresAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering PostgreSQL UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class PostgresServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;
        private const string ReadReplicaConfigKey = "PostgresReadReplicaConnectionStrings";

        /// <summary>
        /// Registers PostgreSQL UDAL services and <see cref="PostgresProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddPostgres(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddPostgres(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers PostgreSQL UDAL services using <see cref="PostgresProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddPostgres(
            this IServiceCollection services,
            Action<PostgresProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddPostgres(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, PostgresProviderRegistration>());

            services.TryAddSingleton<IPostgresFactoryWrapper>(sp =>
            {
                PostgresOptions opts = sp.GetRequiredService<IOptions<PostgresOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new PostgresFactoryWrapper(
                    opts.ConnectionString ?? string.Empty,
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(
            IServiceCollection services,
            PostgresProviderOptions options,
            bool enforceAppToggleWhenNoConnectionString = true)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<PostgresOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(PostgresOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (enforceAppToggleWhenNoConnectionString &&
                             string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUsePostgres);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.PostgresConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.PostgresConnectionNumber)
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

        /// <summary>
        /// Opt-in extension that attaches one or more PostgreSQL Read Replicas to an already-registered
        /// <see cref="IPostgresFactoryWrapper"/> without modifying existing primary registration or business code.
        /// Also exposes <see cref="IPostgresReadFactoryWrapper"/> for compile-time read-only consumers.
        /// </summary>
        public static IServiceCollection AddPostgresReadReplicas(
            this IServiceCollection services,
            Action<DbReadReplicaOptions>? configure = null,
            IObjectPoolStore? poolStore = null,
            IConfiguration? configuration = null)
        {
            ArgumentNullException.ThrowIfNull(services);

            var options = new DbReadReplicaOptions();
            configure?.Invoke(options);

            if (options.Replicas.Count == 0)
            {
                string? configured = configuration?.ResolveConfigValue(EApplicationConfiguration.PostgresReadReplicaConnectionStrings)
                                     ?? Environment.GetEnvironmentVariable(ReadReplicaConfigKey);

                ReadReplicaDiRegistrationHelper.TryPopulateFromDelimitedConfig(options, configured);
            }

            return ReadReplicaDiRegistrationHelper.DecorateWithReadReplicas<
                IPostgresFactoryWrapper,
                IPostgresReadFactoryWrapper,
                ReadReplicaPostgresFactoryWrapper>(
                services,
                EDb.Postgres,
                options,
                (sp, endpoint, connNum) => new PostgresDriverFactory(
                    option: new PostgresConnectOption().SetConnectionString(endpoint.ConnectionString),
                    poolStore: poolStore ?? sp.GetService<IObjectPoolStore>(),
                    connectionNumber: connNum > 0 ? connNum : DefaultConnectionNumber),
                (primary, executor) => new ReadReplicaPostgresFactoryWrapper(primary, executor));
        }

        /// <summary>
        /// Convenience overload attaching PostgreSQL Read Replicas directly from connection strings.
        /// </summary>
        public static IServiceCollection AddPostgresReadReplicas(
            this IServiceCollection services,
            IObjectPoolStore? poolStore,
            params string[] replicaConnectionStrings)
        {
            ArgumentNullException.ThrowIfNull(services);

            return services.AddPostgresReadReplicas(options =>
            {
                foreach (string conn in replicaConnectionStrings)
                {
                    if (!string.IsNullOrWhiteSpace(conn))
                    {
                        options.AddReplica(conn);
                    }
                }
            }, poolStore);
        }
    }
}
