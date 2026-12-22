using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.ZeroMqExtCm;
using Common.Infrastructures.NpOn.ZeroMqExtCm.Connections;
using Common.Infrastructures.NpOn.ZeroMqExtCm.TwoWay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;ZeroMqOptions&gt;</c> DI extensions for ZeroMQ messaging.
    /// </summary>
    public static class NpOnZeroMqServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnZeroMq(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddOptions<ZeroMqOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                    sp.GetService<IConfiguration>()?.GetSection(ZeroMqOptions.SectionName).Bind(opts))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            RegisterZeroMqProducerCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnZeroMq(
            this IServiceCollection services,
            string sectionName,
            Action<ZeroMqOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<ZeroMqOptions>()
                .BindConfiguration(sectionName);

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            RegisterZeroMqProducerCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnZeroMq(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = ZeroMqOptions.SectionName,
            Action<ZeroMqOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<ZeroMqOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            RegisterZeroMqProducerCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnZeroMq(
            this IServiceCollection services,
            Action<ZeroMqOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<ZeroMqOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            RegisterZeroMqProducerCore(services);
            return services;
        }

        internal static void RegisterZeroMqProducerCore(IServiceCollection services)
        {
            services.TryAddSingleton(sp =>
            {
                ZeroMqOptions opts = sp.GetRequiredService<IOptions<ZeroMqOptions>>().Value;
                return new ZeroMqConnectOption
                {
                    IsServerMode = opts.IsServerMode,
                    PoolStore = sp.GetService<IObjectPoolStore>()
                }.SetConnectionString(opts.ConnectionString);
            });

            services.TryAddSingleton(sp =>
            {
                ZeroMqConnectOption opt = sp.GetRequiredService<ZeroMqConnectOption>();
                return new ZeroMqDriver(opt, opt.PoolStore);
            });
            services.TryAddSingleton<IMessagingDriver>(sp => sp.GetRequiredService<ZeroMqDriver>());
            services.TryAddSingleton<IMessagingDriverFactory>(sp =>
            {
                ZeroMqOptions opts = sp.GetRequiredService<IOptions<ZeroMqOptions>>().Value;
                return new ZeroMqDriverFactory(sp.GetRequiredService<ZeroMqConnectOption>(), opts.PoolSize);
            });
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingProducer, ZeroMqMessagingProducer>());
        }
    }
}

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.Extensions
{
    /// <summary>
    /// Configuration options for registering ZeroMQ two-way IPC/TCP messaging.
    /// </summary>
    public sealed class ZeroMqMessagingOptions
    {
        public string? ConnectionString { get; set; }
        public Type[]? HandlerTypes { get; set; }
        public EUrlConfiguration[]? TargetClientUrls { get; set; }
    }

    /// <summary>
    /// Dependency injection and fluent builder extensions for ZeroMQ two-way server/client messaging.
    /// </summary>
    public static class ZeroMqServiceCollectionExtensions
    {
        /// <summary>
        /// Registers ZeroMQ two-way server provider, handlers, and optional multi-client targets on the fluent builder.
        /// </summary>
        public static INpOnMessagingBuilder AddZeroMq(
            this INpOnMessagingBuilder builder,
            Action<ZeroMqMessagingOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            var options = new ZeroMqMessagingOptions();
            configure?.Invoke(options);

            builder.AddZeroMqTwoWay(options.ConnectionString, options.HandlerTypes);

            if (options.TargetClientUrls is { Length: > 0 })
            {
                builder.AddZeroMqMultiClients(options.TargetClientUrls);
            }

            return builder;
        }

        /// <summary>
        /// Registers ZeroMQ two-way server provider and optional handler types on the fluent messaging builder.
        /// </summary>
        public static INpOnMessagingBuilder AddZeroMqTwoWay(
            this INpOnMessagingBuilder builder,
            string? connectionString = null,
            params Type[]? handlerTypes)
        {
            ArgumentNullException.ThrowIfNull(builder);

            builder.Services.AddOptions<ZeroMqOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(ZeroMqOptions.SectionName).Bind(opts);

                    if (!string.IsNullOrWhiteSpace(connectionString))
                    {
                        opts.ConnectionString = connectionString;
                    }
                    else if (config is not null)
                    {
                        int hostPort = config.ResolveConfigValue(EApplicationConfiguration.HostPort).AsDefaultInt();
                        if (hostPort > 0)
                        {
                            opts.ConnectionString = ZeroMqIpcHelper.CombineConnectionStringIpc(hostPort);
                        }
                    }
                })
                .ValidateDataAnnotations()
                .ValidateOnStart();

            RegisterTwoWayHandlers(builder.Services, handlerTypes);

            builder.Services.TryAddSingleton<IZeroMqTwoWayProvider>(provider =>
            {
                ZeroMqOptions opts = provider.GetRequiredService<IOptions<ZeroMqOptions>>().Value;
                var connectOption = new ZeroMqConnectOption()
                    .SetConnectionString(opts.ConnectionString);

                var factoryWrapper = new ZeroMqTwoWayProvider(connectOption);

                var handlers = provider.GetServices<BaseZeroMqTwoWayHandler>().ToArray();
                foreach (var handler in handlers)
                {
                    factoryWrapper += handler;
                }

                return factoryWrapper!;
            });

            builder.Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, ZeroMqTwoWayWakeupService>());

            return builder;
        }

        internal static void RegisterTwoWayHandlers(IServiceCollection services, Type[]? handlerTypes)
        {
            if (handlerTypes == null)
                return;

            foreach (var type in handlerTypes)
            {
                ArgumentNullException.ThrowIfNull(type);
                if (!typeof(BaseZeroMqTwoWayHandler).IsAssignableFrom(type) || type.IsAbstract || type.IsInterface)
                {
                    throw new ArgumentException(
                        $"Handler type '{type.FullName}' must be a non-abstract subclass of {nameof(BaseZeroMqTwoWayHandler)}.",
                        nameof(handlerTypes));
                }

                services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(BaseZeroMqTwoWayHandler), type));
                services.TryAddSingleton(
                    type,
                    provider => provider.GetServices<BaseZeroMqTwoWayHandler>().First(h => h.GetType() == type));
            }
        }

        /// <summary>
        /// Compatibility extension registering ZeroMQ two-way provider and handlers on <see cref="IServiceCollection"/>.
        /// </summary>
        public static IServiceCollection AddZeroMqTwoWay(
            this IServiceCollection services,
            string? connectionString = null,
            params Type[]? handlerTypes)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnMessaging().AddZeroMqTwoWay(connectionString, handlerTypes);
            return services;
        }
    }

    /// <summary>
    /// Hosted wakeup service ensuring the singleton <see cref="IZeroMqTwoWayProvider"/> is built and torn down asynchronously.
    /// </summary>
    public class ZeroMqTwoWayWakeupService : IHostedService
    {
        private readonly IZeroMqTwoWayProvider _provider;
        private readonly ILogger<ZeroMqTwoWayWakeupService>? _logger;

        public ZeroMqTwoWayWakeupService(
            IZeroMqTwoWayProvider provider,
            ILogger<ZeroMqTwoWayWakeupService>? logger = null)
        {
            ArgumentNullException.ThrowIfNull(provider);
            _provider = provider;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (_provider is ZeroMqTwoWayProvider concreteProvider)
            {
                var (success, errorString) = await concreteProvider.BuildFactoryAsync(cancellationToken).ConfigureAwait(false);
                if (!success)
                {
                    _logger?.LogError("Failed to build ZeroMQ TwoWay provider: {Error}", errorString);
                }
                return;
            }

            if (!_provider.BuildFactory(out string? fallbackError))
            {
                _logger?.LogError("Failed to build ZeroMQ TwoWay provider: {Error}", fallbackError);
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_provider is ZeroMqTwoWayProvider concreteProvider)
            {
                await concreteProvider.DestroyInternalAsync().ConfigureAwait(false);
            }
        }
    }
}
