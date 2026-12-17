using Common.Applications.ApplicationsExtensions.NpOn.SqliteAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.SqliteFactory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.Sqlite;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;SqliteOptions&gt;</c> DI extensions for SQLite UDAL services.
    /// </summary>
    public static class NpOnSqliteServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnSqlite(
            this IServiceCollection services,
            string sectionName,
            Action<SqliteOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<SqliteOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            SqliteServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnSqlite(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = SqliteOptions.SectionName,
            Action<SqliteOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<SqliteOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            SqliteServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnSqlite(
            this IServiceCollection services,
            Action<SqliteOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<SqliteOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            SqliteServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnSqlite(
            this IServiceCollection services,
            string connectionString,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            return services.AddNpOnSqlite(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionString = connectionString;
                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.SqliteAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering SQLite UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class SqliteServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 8;

        /// <summary>
        /// Registers SQLite UDAL services and <see cref="SqliteProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddSqlite(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddSqlite(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers SQLite UDAL services using <see cref="SqliteProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddSqlite(
            this IServiceCollection services,
            Action<SqliteProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddSqlite(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, SqliteProviderRegistration>());

            services.TryAddSingleton<ISqliteFactoryWrapper>(sp =>
            {
                SqliteOptions opts = sp.GetRequiredService<IOptions<SqliteOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                IObjectPoolStore? resolvedPoolStore = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                return new SqliteFactoryWrapper(
                    opts.ConnectionString ?? "Data Source=:memory:",
                    resolvedPoolStore,
                    finalConnectionNumber,
                    opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(IServiceCollection services, SqliteProviderOptions options)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<SqliteOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(SqliteOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (string.IsNullOrWhiteSpace(options.ConnectionString) && config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseSqlite);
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
                        string? cfgConn = config.ResolveConfigValue(EApplicationConfiguration.SqliteConnectionString)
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
                                 config.ResolveConfigValue(EApplicationConfiguration.SqliteConnectionNumber)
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
