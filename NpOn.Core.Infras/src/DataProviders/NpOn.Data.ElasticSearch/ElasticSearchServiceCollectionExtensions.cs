using Common.Applications.ApplicationsExtensions.NpOn.ElasticSearchAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.ElasticSearchFactory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.ElasticSearch;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;ElasticSearchOptions&gt;</c> DI extensions for ElasticSearch UDAL services.
    /// </summary>
    public static class NpOnElasticSearchServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnElasticSearch(
            this IServiceCollection services,
            string sectionName,
            Action<ElasticSearchOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<ElasticSearchOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            ElasticSearchServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnElasticSearch(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = ElasticSearchOptions.SectionName,
            Action<ElasticSearchOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<ElasticSearchOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            ElasticSearchServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnElasticSearch(
            this IServiceCollection services,
            Action<ElasticSearchOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<ElasticSearchOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            ElasticSearchServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnElasticSearch(
            this IServiceCollection services,
            string endpoint,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);

            return services.AddNpOnElasticSearch(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = endpoint;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.ElasticSearchAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering ElasticSearch UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class ElasticSearchServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;

        /// <summary>
        /// Registers ElasticSearch UDAL services and <see cref="ElasticSearchProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddElasticSearch(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddElasticSearch(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers ElasticSearch UDAL services using <see cref="ElasticSearchProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddElasticSearch(
            this IServiceCollection services,
            Action<ElasticSearchProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddElasticSearch(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, ElasticSearchProviderRegistration>());

            services.TryAddSingleton<IElasticSearchFactoryWrapper>(sp =>
            {
                ElasticSearchOptions opts = sp.GetRequiredService<IOptions<ElasticSearchOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                _ = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new ElasticSearchFactoryWrapper(
                    opts.ConnectionString ?? string.Empty,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(
            IServiceCollection services,
            ElasticSearchProviderOptions options,
            bool enforceAppToggleWhenNoConnectionString = true)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<ElasticSearchOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(ElasticSearchOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (enforceAppToggleWhenNoConnectionString &&
                             string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseElasticSearch);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.ElasticSearchConnectStrings)
                                                ?? config["ConnectionString"];
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.ElasticSearchConnectionNumber)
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
