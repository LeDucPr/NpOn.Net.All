using Common.Applications.ApplicationsExtensions.NpOn.ClickHouseAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.BaseDbFactory.ReadReplicas;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory.FactoryResults;
using Common.Infrastructures.NpOn.ClickHouseExtCm.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.ClickHouse;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;ClickHouseOptions&gt;</c> DI extensions for ClickHouse UDAL services.
    /// </summary>
    public static class NpOnClickHouseServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnClickHouse(
            this IServiceCollection services,
            string sectionName,
            Action<ClickHouseOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<ClickHouseOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Common.Applications.ApplicationsExtensions.NpOn.ClickHouseAppExtUse.ClickHouseServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnClickHouse(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = ClickHouseOptions.SectionName,
            Action<ClickHouseOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<ClickHouseOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            Common.Applications.ApplicationsExtensions.NpOn.ClickHouseAppExtUse.ClickHouseServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnClickHouse(
            this IServiceCollection services,
            Action<ClickHouseOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<ClickHouseOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Common.Applications.ApplicationsExtensions.NpOn.ClickHouseAppExtUse.ClickHouseServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnClickHouse(
            this IServiceCollection services,
            string connectionString,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return services.AddNpOnClickHouse(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = connectionString;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.ClickHouseAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering ClickHouse UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class ClickHouseServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;
        private const string ReadReplicaConfigKey = "ClickhouseReadReplicaConnectionStrings";
        private const string LegacyReadReplicaConfigKey = "ClickHouseReadReplicaConnectionStrings";

        /// <summary>
        /// Registers ClickHouse UDAL services and <see cref="ClickHouseProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddClickHouse(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddClickHouse(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers ClickHouse UDAL services using <see cref="ClickHouseProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddClickHouse(
            this IServiceCollection services,
            Action<ClickHouseProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddClickHouse(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, ClickHouseProviderRegistration>());

            services.TryAddSingleton<IClickHouseFactoryWrapper>(sp =>
            {
                ClickHouseOptions opts = sp.GetRequiredService<IOptions<ClickHouseOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new ClickHouseFactoryWrapper(
                    opts.ConnectionString ?? string.Empty,
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(
            IServiceCollection services,
            ClickHouseProviderOptions options,
            bool enforceAppToggleWhenNoConnectionString = true)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<ClickHouseOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(ClickHouseOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (enforceAppToggleWhenNoConnectionString &&
                             string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseClickhouse);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.ClickhouseConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.ClickhouseConnectionNumber)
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
        /// Opt-in extension that attaches one or more ClickHouse Read Replica HTTP endpoints to an already-registered
        /// <see cref="IClickHouseFactoryWrapper"/> and exposes <see cref="IClickHouseReadFactoryWrapper"/>.
        /// </summary>
        public static IServiceCollection AddClickHouseReadReplicas(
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
                string? configured = configuration?.ResolveConfigValue(EApplicationConfiguration.ClickhouseReadReplicaConnectionStrings)
                                     ?? Environment.GetEnvironmentVariable(ReadReplicaConfigKey)
                                     ?? Environment.GetEnvironmentVariable(LegacyReadReplicaConfigKey);

                ReadReplicaDiRegistrationHelper.TryPopulateFromDelimitedConfig(options, configured);
            }

            return ReadReplicaDiRegistrationHelper.DecorateWithReadReplicas<
                IClickHouseFactoryWrapper,
                IClickHouseReadFactoryWrapper,
                ReadReplicaClickHouseFactoryWrapper>(
                services,
                EDb.ClickHouse,
                options,
                (sp, endpoint, connNum) =>
                {
                    var opt = new ClickHouseConnectOption();
                    opt.SetConnectionString(endpoint.ConnectionString);
                    return new ClickHouseDriverFactory(
                        option: opt,
                        poolStore: poolStore ?? sp.GetService<IObjectPoolStore>(),
                        connectionNumber: connNum > 0 ? connNum : DefaultConnectionNumber);
                },
                (primary, executor) => new ReadReplicaClickHouseFactoryWrapper(primary, executor));
        }
    }
}
