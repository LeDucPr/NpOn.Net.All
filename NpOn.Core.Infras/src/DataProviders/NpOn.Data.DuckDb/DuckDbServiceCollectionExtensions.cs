using Common.Applications.ApplicationsExtensions.NpOn.DuckDbAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.DuckDbFactory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.DuckDb;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;DuckDbOptions&gt;</c> DI extensions for DuckDB UDAL services.
    /// </summary>
    public static class NpOnDuckDbServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnDuckDb(
            this IServiceCollection services,
            string sectionName,
            Action<DuckDbOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<DuckDbOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            DuckDbServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnDuckDb(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = DuckDbOptions.SectionName,
            Action<DuckDbOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<DuckDbOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            DuckDbServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnDuckDb(
            this IServiceCollection services,
            Action<DuckDbOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<DuckDbOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            DuckDbServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnDuckDb(
            this IServiceCollection services,
            string connectionString,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return services.AddNpOnDuckDb(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = connectionString;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.DuckDbAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering DuckDB UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class DuckDbServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 8;

        /// <summary>
        /// Registers DuckDB UDAL services and <see cref="DuckDbProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddDuckDb(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddDuckDb(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers DuckDB UDAL services using <see cref="DuckDbProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddDuckDb(
            this IServiceCollection services,
            Action<DuckDbProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddDuckDb(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, DuckDbProviderRegistration>());

            services.TryAddSingleton<IDuckDbFactoryWrapper>(sp =>
            {
                DuckDbOptions opts = sp.GetRequiredService<IOptions<DuckDbOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new DuckDbFactoryWrapper(
                    opts.ConnectionString ?? "DataSource=:memory:",
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(IServiceCollection services, DuckDbProviderOptions options)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<DuckDbOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(DuckDbOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (string.IsNullOrWhiteSpace(options.ConnectionString) && config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseDuckDb);
                        if (!string.IsNullOrWhiteSpace(toggle) && !toggle.AsDefaultBool())
                        {
                            opts.Enabled = false;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(options.ConnectionString))
                    {
                        opts.ConnectionString = options.ConnectionString;
                    }
                    else if (config is not null)
                    {
                        string? cfgConn = config.ResolveConfigValue(EApplicationConfiguration.DuckDbConnectionString)
                                          ?? config["ConnectionString"];
                        if (!string.IsNullOrWhiteSpace(cfgConn))
                        {
                            opts.ConnectionString = cfgConn;
                        }
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.DuckDbConnectionNumber)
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
