using Grpc.Core.Interceptors;
using Grpc.Net.Client.Balancer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;
using ProtoBuf.Grpc.Server;

namespace NpOn.Grpc.Extensions;

/// <summary>
/// Dependency injection extensions for configuring NpOn Code-First gRPC server and load-balanced client infrastructure.
/// </summary>
public static class AddGrpcServiceCollectionExtensions
{
    public static INpOnGrpcBuilder AddNpOnCodeFirstGrpc(
        this IServiceCollection services,
        Action<NpOnGrpcOptions>? configure = null)
    {
        return services.AddNpOnGrpc(configuration: null, sectionName: NpOnGrpcOptions.SectionName, configure: configure);
    }

    public static INpOnGrpcBuilder AddNpOnGrpc(
        this IServiceCollection services,
        Action<NpOnGrpcOptions>? configure = null)
    {
        return services.AddNpOnGrpc(configuration: null, sectionName: NpOnGrpcOptions.SectionName, configure: configure);
    }

    public static INpOnGrpcBuilder AddNpOnGrpc(
        this IServiceCollection services,
        IConfiguration? configuration,
        string sectionName = NpOnGrpcOptions.SectionName,
        Action<NpOnGrpcOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        OptionsBuilder<NpOnGrpcOptions> grpcOptionsBuilder = services.AddOptions<NpOnGrpcOptions>();
        if (configuration is not null)
        {
            grpcOptionsBuilder.Bind(configuration.GetSection(sectionName));
        }
        else if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            grpcOptionsBuilder.BindConfiguration(sectionName);
        }

        if (configure is not null)
        {
            grpcOptionsBuilder.Configure(configure);
        }

        grpcOptionsBuilder.ValidateDataAnnotations().ValidateOnStart();

        OptionsBuilder<InterServiceAuthOptions> authOptionsBuilder = services.AddOptions<InterServiceAuthOptions>();
        if (configuration is not null)
        {
            authOptionsBuilder.Bind(configuration.GetSection(InterServiceAuthOptions.SectionName));
        }
        else if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            authOptionsBuilder.BindConfiguration(InterServiceAuthOptions.SectionName);
        }

        authOptionsBuilder.ValidateDataAnnotations().ValidateOnStart();

        var resolvedOptions = new NpOnGrpcOptions();
        if (configuration is not null)
        {
            configuration.GetSection(sectionName).Bind(resolvedOptions);
        }

        configure?.Invoke(resolvedOptions);

        int safeMessageSize = resolvedOptions.MaxMessageSizeBytes > 0
            ? resolvedOptions.MaxMessageSizeBytes
            : InterServiceAuthConfigHelper.DefaultGrpcMaxMessageSizeBytes;
        int safeDnsRefreshSeconds = resolvedOptions.DnsRefreshSeconds > 0
            ? resolvedOptions.DnsRefreshSeconds
            : NpOnGrpcOptions.DefaultDnsRefreshSeconds;

        services.AddLogging();

        if (resolvedOptions.EnableCodeFirstReflection)
        {
            services.AddCodeFirstGrpcReflection();
        }

        services.AddCodeFirstGrpc(config =>
        {
            config.ResponseCompressionLevel = System.IO.Compression.CompressionLevel.NoCompression;
            config.MaxReceiveMessageSize = safeMessageSize;
            config.MaxSendMessageSize = safeMessageSize;
        });

        if (resolvedOptions.EnableUnencrypted)
        {
            AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        }

        services.TryAddSingleton<ResolverFactory>(sp =>
        {
            NpOnGrpcOptions opts = sp.GetService<IOptions<NpOnGrpcOptions>>()?.Value ?? resolvedOptions;
            int refresh = opts.DnsRefreshSeconds > 0 ? opts.DnsRefreshSeconds : safeDnsRefreshSeconds;
            return new DnsResolverFactory(refreshInterval: TimeSpan.FromSeconds(refresh));
        });

        services.AddGrpc(grpcOptions =>
        {
            grpcOptions.MaxReceiveMessageSize = safeMessageSize;
            grpcOptions.MaxSendMessageSize = safeMessageSize;
        });

        return new NpOnGrpcBuilder(services);
    }

    public static IServiceCollection AddGrpcServerInterceptor<TInterceptor>(this IServiceCollection services)
        where TInterceptor : Interceptor
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<TInterceptor>();
        return services;
    }
}
