using Common.Applications.ApplicationsExtensions.NpOn.MySqlAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.BaseDbFactory.ReadReplicas;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.MySqlFactory;
using Common.Infrastructures.DbFactories.NpOn.MySqlFactory.FactoryResults;
using Common.Infrastructures.NpOn.MySqlExtCm.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.MySql;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;MySqlOptions&gt;</c> DI extensions for MySQL UDAL services.
    /// </summary>
    public static class NpOnMySqlServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnMySql(
            this IServiceCollection services,
            string sectionName,
            Action<MySqlOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MySqlOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MySqlServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMySql(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = MySqlOptions.SectionName,
            Action<MySqlOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<MySqlOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            MySqlServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMySql(
            this IServiceCollection services,
            Action<MySqlOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MySqlOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MySqlServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMySql(
            this IServiceCollection services,
            string connectionString,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return services.AddNpOnMySql(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = connectionString;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.MySqlAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering MySQL UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class MySqlServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;
        private const string ReadReplicaConfigKey = "MySqlReadReplicaConnectionStrings";

        /// <summary>
        /// Registers MySQL UDAL services and <see cref="MySqlProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddMySql(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddMySql(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers MySQL UDAL services using <see cref="MySqlProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddMySql(
            this IServiceCollection services,
            Action<MySqlProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddMySql(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, MySqlProviderRegistration>());

            services.TryAddSingleton<IMySqlFactoryWrapper>(sp =>
            {
                MySqlOptions opts = sp.GetRequiredService<IOptions<MySqlOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new MySqlFactoryWrapper(
                    opts.ConnectionString ?? string.Empty,
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(
            IServiceCollection services,
            MySqlProviderOptions options,
            bool enforceAppToggleWhenNoConnectionString = true)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<MySqlOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(MySqlOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (enforceAppToggleWhenNoConnectionString &&
                             string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseMySql);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.MySqlConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.MySqlConnectionNumber)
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
        /// Opt-in extension that attaches one or more MySQL Read Replicas to an already-registered
        /// <see cref="IMySqlFactoryWrapper"/> and exposes <see cref="IMySqlReadFactoryWrapper"/>.
        /// </summary>
        public static IServiceCollection AddMySqlReadReplicas(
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
                string? configured = configuration?.ResolveConfigValue(EApplicationConfiguration.MySqlReadReplicaConnectionStrings)
                                     ?? Environment.GetEnvironmentVariable(ReadReplicaConfigKey);
                ReadReplicaDiRegistrationHelper.TryPopulateFromDelimitedConfig(options, configured);
            }

            return ReadReplicaDiRegistrationHelper.DecorateWithReadReplicas<
                IMySqlFactoryWrapper,
                IMySqlReadFactoryWrapper,
                ReadReplicaMySqlFactoryWrapper>(
                services,
                EDb.MySql,
                options,
                (sp, endpoint, connNum) => new MySqlDriverFactory(
                    option: new MySqlConnectOption().SetConnectionString(endpoint.ConnectionString),
                    poolStore: poolStore ?? sp.GetService<IObjectPoolStore>(),
                    connectionNumber: connNum > 0 ? connNum : DefaultConnectionNumber),
                (primary, executor) => new ReadReplicaMySqlFactoryWrapper(primary, executor));
        }
    }
}
