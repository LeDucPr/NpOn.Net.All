using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.RabbitMqExtMs;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Senders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;RabbitMqOptions&gt;</c> DI extensions for RabbitMQ messaging.
    /// </summary>
    public static class NpOnRabbitMqServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnRabbitMq(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddOptions<RabbitMqOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                    sp.GetService<IConfiguration>()?.GetSection(RabbitMqOptions.SectionName).Bind(opts))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Common.Applications.ApplicationsExtensions.NpOn.RabbitMqAppExtUse.RabbitMqServiceCollectionExtensions.RegisterRabbitMqCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnRabbitMq(
            this IServiceCollection services,
            string sectionName,
            Action<RabbitMqOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<RabbitMqOptions>()
                .BindConfiguration(sectionName);

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            Common.Applications.ApplicationsExtensions.NpOn.RabbitMqAppExtUse.RabbitMqServiceCollectionExtensions.RegisterRabbitMqCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnRabbitMq(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = RabbitMqOptions.SectionName,
            Action<RabbitMqOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<RabbitMqOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            Common.Applications.ApplicationsExtensions.NpOn.RabbitMqAppExtUse.RabbitMqServiceCollectionExtensions.RegisterRabbitMqCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnRabbitMq(
            this IServiceCollection services,
            Action<RabbitMqOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<RabbitMqOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Common.Applications.ApplicationsExtensions.NpOn.RabbitMqAppExtUse.RabbitMqServiceCollectionExtensions.RegisterRabbitMqCore(services);
            return services;
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.RabbitMqAppExtUse
{
    /// <summary>
    /// Configuration options for registering RabbitMQ connection and producer services.
    /// </summary>
    public sealed class RabbitMqMessagingOptions
    {
        public string? ConnectionString { get; set; }
        public string? ExchangeName { get; set; }
    }

    /// <summary>
    /// Dependency injection and fluent builder extensions for RabbitMQ messaging.
    /// </summary>
    public static class RabbitMqServiceCollectionExtensions
    {
        public static INpOnMessagingBuilder AddRabbitMq(
            this INpOnMessagingBuilder builder,
            Action<RabbitMqMessagingOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(configure);
            return AddRabbitMqCore(builder, configure);
        }

        public static INpOnMessagingBuilder AddRabbitMq(
            this INpOnMessagingBuilder builder,
            string? rabbitMqConnectString = null,
            string? exchangeName = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return AddRabbitMqCore(builder, options =>
            {
                options.ConnectionString = rabbitMqConnectString;
                options.ExchangeName = exchangeName;
            });
        }

        private static INpOnMessagingBuilder AddRabbitMqCore(
            INpOnMessagingBuilder builder,
            Action<RabbitMqMessagingOptions>? configure)
        {
            var legacyOptions = new RabbitMqMessagingOptions();
            configure?.Invoke(legacyOptions);

            builder.Services.AddOptions<RabbitMqOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(RabbitMqOptions.SectionName).Bind(opts);

                    if (!string.IsNullOrWhiteSpace(legacyOptions.ConnectionString))
                        opts.ConnectionString = legacyOptions.ConnectionString;
                    else if (config is not null)
                    {
                        string? cfgConn = config.ResolveConfigValue(EApplicationConfiguration.RabbitMqConnection);
                        if (!string.IsNullOrWhiteSpace(cfgConn))
                            opts.ConnectionString = cfgConn;
                    }

                    if (!string.IsNullOrWhiteSpace(legacyOptions.ExchangeName))
                        opts.ExchangeName = legacyOptions.ExchangeName;
                    else if (config is not null)
                    {
                        string? cfgEx = config.ResolveConfigValue(EApplicationConfiguration.RabbitMqExchangeName);
                        if (!string.IsNullOrWhiteSpace(cfgEx))
                            opts.ExchangeName = cfgEx;
                    }
                })
                .ValidateDataAnnotations()
                .ValidateOnStart();

            RegisterRabbitMqCore(builder.Services);
            return builder;
        }

        internal static void RegisterRabbitMqCore(IServiceCollection services)
        {
            services.TryAddSingleton<IRabbitMqConnection>(sp =>
            {
                RabbitMqOptions opts = sp.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
                return new RabbitMqConnection(
                    opts.ConnectionString,
                    opts.ExchangeName,
                    sp.GetService<ILogger<RabbitMqConnection>>());
            });

            services.TryAddSingleton<IRabbitMqProducer, RabbitMqProducer>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingProducer, RabbitMqMessagingProducer>());
        }

        public static IServiceCollection AddRabbitMq(
            this IServiceCollection services,
            string? rabbitMqConnectString = null,
            string? exchangeName = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnMessaging().AddRabbitMq(rabbitMqConnectString, exchangeName);
            return services;
        }

        public static IServiceCollection AddRabbitMq(
            this IServiceCollection services,
            Action<RabbitMqMessagingOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnMessaging().AddRabbitMq(configure);
            return services;
        }
    }
}
