using Common.Applications.ApplicationsExtensions.NpOn.MongoDbAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.MongoDbFactory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.MongoDb;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;MongoDbOptions&gt;</c> DI extensions for MongoDB UDAL services.
    /// </summary>
    public static class NpOnMongoDbServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnMongoDb(
            this IServiceCollection services,
            string sectionName,
            Action<MongoDbOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MongoDbOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MongoDbServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMongoDb(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = MongoDbOptions.SectionName,
            Action<MongoDbOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<MongoDbOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            MongoDbServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMongoDb(
            this IServiceCollection services,
            Action<MongoDbOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MongoDbOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MongoDbServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMongoDb(
            this IServiceCollection services,
            string connectionString,
            string databaseName = "np_on_db",
            string? collectionName = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return services.AddNpOnMongoDb(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = connectionString;
                opts.DatabaseName = databaseName;
                opts.CollectionName = collectionName;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.MongoDbAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering MongoDB UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class MongoDbServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 100;

        /// <summary>
        /// Registers MongoDB UDAL services and <see cref="MongoDbProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddMongoDb(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddMongoDb(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers MongoDB UDAL services using <see cref="MongoDbProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddMongoDb(
            this IServiceCollection services,
            Action<MongoDbProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddMongoDb(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, MongoDbProviderRegistration>());

            services.TryAddSingleton<IMongoDbFactoryWrapper>(sp =>
            {
                MongoDbOptions opts = sp.GetRequiredService<IOptions<MongoDbOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new MongoDbFactoryWrapper(
                    opts.ConnectionString ?? string.Empty,
                    string.IsNullOrWhiteSpace(opts.DatabaseName) ? "np_on_db" : opts.DatabaseName,
                    opts.CollectionName,
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(IServiceCollection services, MongoDbProviderOptions options)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<MongoDbOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(MongoDbOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (string.IsNullOrWhiteSpace(options.ConnectionString) && config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseMongoDb);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.MongoDbConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (!string.IsNullOrWhiteSpace(options.DatabaseName))
                    {
                        opts.DatabaseName = options.DatabaseName;
                    }
                    else if (config is not null)
                    {
                        string? cfgDb = config.ResolveConfigValue(EApplicationConfiguration.MongoDbDatabaseName);
                        if (!string.IsNullOrWhiteSpace(cfgDb))
                        {
                            opts.DatabaseName = cfgDb;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(options.CollectionName))
                    {
                        opts.CollectionName = options.CollectionName;
                    }
                    else if (string.IsNullOrWhiteSpace(opts.CollectionName) && config is not null)
                    {
                        opts.CollectionName = config.ResolveConfigValue(EApplicationConfiguration.MongoDbCollectionName);
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.MongoDbConnectionNumber)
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
