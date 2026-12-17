using Common.Applications.ApplicationsExtensions.NpOn.MssqlAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.BaseDbFactory.ReadReplicas;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.MssqlFactory;
using Common.Infrastructures.DbFactories.NpOn.MssqlFactory.FactoryResults;
using Common.Infrastructures.NpOn.MssqlExtCm.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.Mssql;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;MssqlOptions&gt;</c> DI extensions for SQL Server (MSSQL) UDAL services.
    /// </summary>
    public static class NpOnMssqlServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnMssql(
            this IServiceCollection services,
            string sectionName,
            Action<MssqlOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MssqlOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MssqlServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMssql(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = MssqlOptions.SectionName,
            Action<MssqlOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<MssqlOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            MssqlServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMssql(
            this IServiceCollection services,
            Action<MssqlOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MssqlOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MssqlServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMssql(
            this IServiceCollection services,
            string connectionString,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return services.AddNpOnMssql(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = connectionString;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.MssqlAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering SQL Server (MSSQL) UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class MssqlServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;
        private const string ReadReplicaConfigKey = "MssqlReadReplicaConnectionStrings";

        /// <summary>
        /// Registers SQL Server (MSSQL) UDAL services and <see cref="MssqlProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddMssql(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddMssql(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers SQL Server (MSSQL) UDAL services using <see cref="MssqlProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddMssql(
            this IServiceCollection services,
            Action<MssqlProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddMssql(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, MssqlProviderRegistration>());

            services.TryAddSingleton<IMssqlFactoryWrapper>(sp =>
            {
                MssqlOptions opts = sp.GetRequiredService<IOptions<MssqlOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new MssqlFactoryWrapper(
                    opts.ConnectionString ?? string.Empty,
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(
            IServiceCollection services,
            MssqlProviderOptions options,
            bool enforceAppToggleWhenNoConnectionString = true)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<MssqlOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(MssqlOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (enforceAppToggleWhenNoConnectionString &&
                             string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseMssql);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.MssqlConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.MssqlConnectionNumber)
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
        /// Opt-in extension that attaches one or more SQL Server Read Replicas (or Always On AG
        /// <c>ApplicationIntent=ReadOnly</c> listeners) to an already-registered <see cref="IMssqlFactoryWrapper"/>
        /// and exposes <see cref="IMssqlReadFactoryWrapper"/>.
        /// </summary>
        public static IServiceCollection AddMssqlReadReplicas(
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
                string? configured = configuration?.ResolveConfigValue(EApplicationConfiguration.MssqlReadReplicaConnectionStrings)
                                     ?? Environment.GetEnvironmentVariable(ReadReplicaConfigKey);
                ReadReplicaDiRegistrationHelper.TryPopulateFromDelimitedConfig(options, configured);
            }

            return ReadReplicaDiRegistrationHelper.DecorateWithReadReplicas<
                IMssqlFactoryWrapper,
                IMssqlReadFactoryWrapper,
                ReadReplicaMssqlFactoryWrapper>(
                services,
                EDb.Mssql,
                options,
                (sp, endpoint, connNum) => new MssqlDriverFactory(
                    option: new MssqlConnectOption().SetConnectionString(endpoint.ConnectionString),
                    poolStore: poolStore ?? sp.GetService<IObjectPoolStore>(),
                    connectionNumber: connNum > 0 ? connNum : DefaultConnectionNumber),
                (primary, executor) => new ReadReplicaMssqlFactoryWrapper(primary, executor));
        }
    }
}
