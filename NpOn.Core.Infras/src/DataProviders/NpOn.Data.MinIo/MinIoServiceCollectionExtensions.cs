using Common.Applications.ApplicationsExtensions.NpOn.MinIoAppExtUse;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Infrastructures.DbFactories.NpOn.MinIoFactory;
using Common.Infrastructures.NpOn.MinIoExtCm.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Data.MinIo;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;MinIoOptions&gt;</c> DI extensions for MinIO object storage UDAL services.
    /// </summary>
    public static class NpOnMinIoServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnMinIo(
            this IServiceCollection services,
            string sectionName,
            Action<MinIoOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MinIoOptions>()
                .BindConfiguration(sectionName)
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MinIoServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMinIo(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = MinIoOptions.SectionName,
            Action<MinIoOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<MinIoOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            MinIoServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMinIo(
            this IServiceCollection services,
            Action<MinIoOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<MinIoOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            MinIoServiceCollectionExtensions.RegisterInfrastructure(services);
            return services;
        }

        public static IServiceCollection AddNpOnMinIo(
            this IServiceCollection services,
            string endpointOrConnectionString,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpointOrConnectionString);

            return services.AddNpOnMinIo(opts =>
            {
                opts.Enabled = true;
                if (endpointOrConnectionString.Contains('=', StringComparison.Ordinal))
                {
                    opts.ConnectionString = endpointOrConnectionString;
                }
                else
                {
                    opts.Endpoint = endpointOrConnectionString;
                }

                opts.ConnectionNumber = connectionNumber;
                opts.PoolStore = poolStore;
            });
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.MinIoAppExtUse
{
    /// <summary>
    /// Dependency injection compatibility extensions for registering MinIO UDAL services on <see cref="IServiceCollection"/>.
    /// </summary>
    public static class MinIoServiceCollectionExtensions
    {
        internal const int DefaultConnectionNumber = 16;

        /// <summary>
        /// Registers MinIO UDAL services and <see cref="MinIoProviderRegistration"/>.
        /// </summary>
        public static IServiceCollection AddMinIo(
            this IServiceCollection services,
            string? connectionString = null,
            int? connectionNumber = null,
            IObjectPoolStore? poolStore = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnData().AddMinIo(connectionString, connectionNumber, poolStore);
            return services;
        }

        /// <summary>
        /// Registers MinIO UDAL services using <see cref="MinIoProviderOptions"/>.
        /// </summary>
        public static IServiceCollection AddMinIo(
            this IServiceCollection services,
            Action<MinIoProviderOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnData().AddMinIo(configure);
            return services;
        }

        internal static void RegisterInfrastructure(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddNpOnData();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<INpOnDbProviderRegistration, MinIoProviderRegistration>());

            services.TryAddSingleton<IMinIoFactoryWrapper>(sp =>
            {
                MinIoOptions opts = sp.GetRequiredService<IOptions<MinIoOptions>>().Value;
                int finalConnectionNumber = opts.ConnectionNumber is > 0
                    ? opts.ConnectionNumber.Value
                    : DefaultConnectionNumber;
                _ = opts.PoolStore ?? sp.GetService<IObjectPoolStore>();

                if (!string.IsNullOrWhiteSpace(opts.Endpoint) ||
                    !string.IsNullOrWhiteSpace(opts.AccessKey) ||
                    !string.IsNullOrWhiteSpace(opts.SecretKey))
                {
                    var connectOptions = new MinIoConnectOptions()
                        .SetEndpoint(opts.Endpoint ?? string.Empty)
                        .SetCredentials(opts.AccessKey ?? string.Empty, opts.SecretKey ?? string.Empty)
                        .SetRegion(opts.Region)
                        .SetUseSsl(opts.UseSsl);

                    if (!string.IsNullOrWhiteSpace(opts.DefaultBucket))
                    {
                        connectOptions.SetDefaultBucket(opts.DefaultBucket);
                    }

                    if (opts.ObjectLock != null)
                    {
                        connectOptions.SetObjectLock(opts.ObjectLock);
                    }

                    return new MinIoFactoryWrapper(connectOptions, finalConnectionNumber, opts.IsUseCaching);
                }

                if (!string.IsNullOrWhiteSpace(opts.ConnectionString))
                {
                    return new MinIoFactoryWrapper(opts.ConnectionString, finalConnectionNumber, opts.IsUseCaching);
                }

                var fallbackOptions = new MinIoConnectOptions()
                    .SetEndpoint(opts.Endpoint ?? string.Empty)
                    .SetCredentials(opts.AccessKey ?? string.Empty, opts.SecretKey ?? string.Empty)
                    .SetRegion(opts.Region)
                    .SetUseSsl(opts.UseSsl);

                if (!string.IsNullOrWhiteSpace(opts.DefaultBucket))
                {
                    fallbackOptions.SetDefaultBucket(opts.DefaultBucket);
                }

                return new MinIoFactoryWrapper(fallbackOptions, finalConnectionNumber, opts.IsUseCaching);
            });
        }

        internal static void RegisterCore(IServiceCollection services, MinIoProviderOptions options)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(options);

            services.AddOptions<MinIoOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(MinIoOptions.SectionName).Bind(opts);

                    if (!options.Enabled)
                    {
                        opts.Enabled = false;
                    }
                    else if (string.IsNullOrWhiteSpace(options.ConnectionString) &&
                             string.IsNullOrWhiteSpace(options.Endpoint) &&
                             config is not null)
                    {
                        string? toggle = config.ResolveConfigValue(EApplicationConfiguration.IsUseMinIo);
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
                        opts.ConnectionString = config.ResolveConfigValue(EApplicationConfiguration.MinIoConnectionString)
                                                ?? config["ConnectionString"];
                    }

                    if (!string.IsNullOrWhiteSpace(options.Endpoint))
                    {
                        opts.Endpoint = options.Endpoint;
                    }
                    else if (string.IsNullOrWhiteSpace(opts.Endpoint) && config is not null)
                    {
                        opts.Endpoint = config.ResolveConfigValue(EApplicationConfiguration.MinIoEndpoint);
                    }

                    if (!string.IsNullOrWhiteSpace(options.AccessKey))
                    {
                        opts.AccessKey = options.AccessKey;
                    }
                    else if (string.IsNullOrWhiteSpace(opts.AccessKey) && config is not null)
                    {
                        opts.AccessKey = config.ResolveConfigValue(EApplicationConfiguration.MinIoAccessKey);
                    }

                    if (!string.IsNullOrWhiteSpace(options.SecretKey))
                    {
                        opts.SecretKey = options.SecretKey;
                    }
                    else if (string.IsNullOrWhiteSpace(opts.SecretKey) && config is not null)
                    {
                        opts.SecretKey = config.ResolveConfigValue(EApplicationConfiguration.MinIoSecretKey);
                    }

                    opts.Region = options.Region;
                    opts.UseSsl = options.UseSsl;
                    if (!string.IsNullOrWhiteSpace(options.DefaultBucket))
                    {
                        opts.DefaultBucket = options.DefaultBucket;
                    }
                    if (options.ObjectLock is not null)
                    {
                        opts.ObjectLock = options.ObjectLock;
                    }

                    if (options.ConnectionNumber is > 0)
                    {
                        opts.ConnectionNumber = options.ConnectionNumber;
                    }
                    else if (!opts.ConnectionNumber.HasValue && config is not null &&
                             int.TryParse(
                                 config.ResolveConfigValue(EApplicationConfiguration.MinIoConnectionNumber)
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
