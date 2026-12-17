using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.KafkaExtCm;
using Common.Infrastructures.NpOn.KafkaExtCm.Configs;
using Common.Infrastructures.NpOn.KafkaExtCm.Senders;
using Common.Infrastructures.NpOn.KafkaExtCm.Topics;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// V3 <c>IOptions&lt;KafkaOptions&gt;</c> DI extensions for Apache Kafka / Redpanda messaging.
    /// </summary>
    public static class NpOnKafkaServiceCollectionExtensions
    {
        public static IServiceCollection AddNpOnKafka(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.AddOptions<KafkaOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                    sp.GetService<IConfiguration>()?.GetSection(KafkaOptions.SectionName).Bind(opts))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Common.Applications.ApplicationsExtensions.NpOn.KafkaAppExtUse.KafkaServiceCollectionExtensions.RegisterKafkaCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnKafka(
            this IServiceCollection services,
            string sectionName,
            Action<KafkaOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<KafkaOptions>()
                .BindConfiguration(sectionName);

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            Common.Applications.ApplicationsExtensions.NpOn.KafkaAppExtUse.KafkaServiceCollectionExtensions.RegisterKafkaCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnKafka(
            this IServiceCollection services,
            IConfiguration configuration,
            string sectionName = KafkaOptions.SectionName,
            Action<KafkaOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

            var optionsBuilder = services.AddOptions<KafkaOptions>()
                .Bind(configuration.GetSection(sectionName));

            if (configure is not null)
            {
                optionsBuilder.Configure(configure);
            }

            optionsBuilder.ValidateDataAnnotations().ValidateOnStart();
            Common.Applications.ApplicationsExtensions.NpOn.KafkaAppExtUse.KafkaServiceCollectionExtensions.RegisterKafkaCore(services);
            return services;
        }

        public static IServiceCollection AddNpOnKafka(
            this IServiceCollection services,
            Action<KafkaOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<KafkaOptions>()
                .Configure(configure)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            Common.Applications.ApplicationsExtensions.NpOn.KafkaAppExtUse.KafkaServiceCollectionExtensions.RegisterKafkaCore(services);
            return services;
        }
    }
}

namespace Common.Applications.ApplicationsExtensions.NpOn.KafkaAppExtUse
{
    /// <summary>
    /// Configuration options for registering Kafka producer and topic infrastructure.
    /// </summary>
    public sealed class KafkaMessagingOptions
    {
        public string? ConnectionString { get; set; }
        public string? TopicName { get; set; }
        public string? SaslUsername { get; set; }
        public string? SaslPassword { get; set; }
        public SaslMechanism SaslMechanism { get; set; } = SaslMechanism.ScramSha256;
        public int Partitions { get; set; } = 1;
        public short ReplicationFactor { get; set; } = 1;
        public bool EnsureTopicOnStartup { get; set; } = true;
    }

    /// <summary>
    /// Dependency injection and fluent builder extensions for Kafka messaging.
    /// </summary>
    public static class KafkaServiceCollectionExtensions
    {
        public static INpOnMessagingBuilder AddKafka(
            this INpOnMessagingBuilder builder,
            Action<KafkaMessagingOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(configure);
            return AddKafkaCore(builder, configure);
        }

        public static INpOnMessagingBuilder AddKafka(
            this INpOnMessagingBuilder builder,
            string? kafkaConnectionString = null,
            string? topicName = null,
            string? saslUsername = null,
            string? saslPassword = null)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return AddKafkaCore(builder, options =>
            {
                options.ConnectionString = kafkaConnectionString;
                options.TopicName = topicName;
                options.SaslUsername = saslUsername;
                options.SaslPassword = saslPassword;
            });
        }

        private static INpOnMessagingBuilder AddKafkaCore(
            INpOnMessagingBuilder builder,
            Action<KafkaMessagingOptions>? configure)
        {
            var legacyOptions = new KafkaMessagingOptions();
            configure?.Invoke(legacyOptions);

            builder.Services.AddOptions<KafkaOptions>()
                .Configure<IServiceProvider>((opts, sp) =>
                {
                    IConfiguration? config = sp.GetService<IConfiguration>();
                    config?.GetSection(KafkaOptions.SectionName).Bind(opts);

                    if (!string.IsNullOrWhiteSpace(legacyOptions.ConnectionString))
                        opts.BootstrapServers = legacyOptions.ConnectionString;
                    else if (config is not null)
                    {
                        string? cfgConn = config.ResolveConfigValue(EApplicationConfiguration.KafkaConnection);
                        if (!string.IsNullOrWhiteSpace(cfgConn))
                            opts.BootstrapServers = cfgConn;
                    }

                    if (!string.IsNullOrWhiteSpace(legacyOptions.TopicName))
                        opts.TopicName = legacyOptions.TopicName;
                    else if (config is not null)
                    {
                        string? cfgTopic = config.ResolveConfigValue(EApplicationConfiguration.KafkaTopicName);
                        if (!string.IsNullOrWhiteSpace(cfgTopic))
                            opts.TopicName = cfgTopic;
                    }

                    if (!string.IsNullOrWhiteSpace(legacyOptions.SaslUsername))
                        opts.SaslUsername = legacyOptions.SaslUsername;
                    else if (string.IsNullOrWhiteSpace(opts.SaslUsername) && config is not null)
                        opts.SaslUsername = config.ResolveConfigValue(EApplicationConfiguration.SaslUsername);

                    if (!string.IsNullOrWhiteSpace(legacyOptions.SaslPassword))
                        opts.SaslPassword = legacyOptions.SaslPassword;
                    else if (string.IsNullOrWhiteSpace(opts.SaslPassword) && config is not null)
                        opts.SaslPassword = config.ResolveConfigValue(EApplicationConfiguration.SaslPassword);

                    opts.SaslMechanism = legacyOptions.SaslMechanism;
                    opts.Partitions = Math.Max(1, legacyOptions.Partitions);
                    opts.ReplicationFactor = Math.Max((short)1, legacyOptions.ReplicationFactor);
                    opts.EnsureTopicOnStartup = legacyOptions.EnsureTopicOnStartup;
                })
                .ValidateDataAnnotations()
                .ValidateOnStart();

            RegisterKafkaCore(builder.Services);
            return builder;
        }

        internal static void RegisterKafkaCore(IServiceCollection services)
        {
            services.TryAddSingleton<IKafkaTopic>(sp =>
            {
                KafkaOptions opts = sp.GetRequiredService<IOptions<KafkaOptions>>().Value;
                var configBuilder = new KafkaClientConfigBuilder();
                configBuilder.SetServerUrl(opts.BootstrapServers);
                if (!string.IsNullOrEmpty(opts.SaslUsername) && !string.IsNullOrEmpty(opts.SaslPassword))
                {
                    configBuilder.SetUseSasl(opts.SaslUsername, opts.SaslPassword, opts.SaslMechanism);
                }

                ClientConfig clientConfig = configBuilder.Build();
                int partitions = Math.Max(1, opts.Partitions);
                short replicationFactor = Math.Max((short)1, opts.ReplicationFactor);

                return KafkaTopic.CreateDeferred(clientConfig, opts.TopicName, partitions, replicationFactor);
            });

            services.TryAddSingleton<IKafkaProducer, KafkaProducer>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagingProducer, KafkaMessagingProducer>());

            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, KafkaTopicInitializationHostedService>());
        }

        public static IServiceCollection AddKafka(
            this IServiceCollection services,
            string? kafkaConnectionString = null,
            string? topicName = null,
            string? saslUsername = null,
            string? saslPassword = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddNpOnMessaging().AddKafka(kafkaConnectionString, topicName, saslUsername, saslPassword);
            return services;
        }

        public static IServiceCollection AddKafka(
            this IServiceCollection services,
            Action<KafkaMessagingOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);
            services.AddNpOnMessaging().AddKafka(configure);
            return services;
        }
    }

    internal sealed class KafkaTopicInitializationHostedService(
        IKafkaTopic kafkaTopic,
        IOptions<KafkaOptions> options,
        ILogger<KafkaTopicInitializationHostedService>? logger = null) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (!options.Value.EnsureTopicOnStartup ||
                string.IsNullOrWhiteSpace(options.Value.TopicName) ||
                kafkaTopic is not KafkaTopic concreteTopic)
            {
                return;
            }

            try
            {
                await concreteTopic.EnsureTopicCreatedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(
                    ex,
                    "Deferred Kafka topic creation check failed for '{TopicName}'.",
                    concreteTopic.GetTopicName());
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
