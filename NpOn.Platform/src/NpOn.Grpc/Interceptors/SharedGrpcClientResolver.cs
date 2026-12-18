using System.Security.Cryptography.X509Certificates;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonMode;
using Grpc.Core;
using Grpc.Net.Client.Configuration;
using Grpc.Net.ClientFactory;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;
using ProtoBuf.Grpc.ClientFactory;

namespace NpOn.Grpc.Interceptors;

/// <summary>
/// Base abstraction allowing downstream services to self-register load-balanced gRPC clients.
/// </summary>
public abstract class SharedGrpcClientResolver
{
    protected abstract Func<IServiceCollection, string, Task>? RegistrationAction { get; }

    public void SelfRegisterGrpcClientLoadBalancing(IServiceCollection services, string url)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddTransient<SharedGrpcInterceptor>();
        RegistrationAction?.Invoke(services, url);
    }
}

/// <summary>
/// Delegate-backed implementation of <see cref="SharedGrpcClientResolver"/> for inline client registration.
/// </summary>
public sealed class ActionGrpcClientResolver(Action<IServiceCollection, string> registerAction) : SharedGrpcClientResolver
{
    protected override Func<IServiceCollection, string, Task> RegistrationAction =>
        (services, url) =>
        {
            registerAction(services, url);
            return Task.CompletedTask;
        };
}

/// <summary>
/// Fluent extensions for registering load-balanced Code-First and resilient gRPC clients.
/// </summary>
public static class SharedGrpcClientResolverExtensions
{
    /// <summary>
    /// Registers a Code-First protobuf-net.Grpc client resolved from <see cref="IConfiguration"/> and <see cref="EUrlConfiguration"/>.
    /// </summary>
    public static IServiceCollection AddCodeFirstConnectService<TService>(
        this IServiceCollection services,
        IConfiguration configuration,
        EUrlConfiguration eUrlConfiguration)
        where TService : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        string? url = configuration.ResolveConfigValue(eUrlConfiguration);
        return services.AddConnectService(
            new ActionGrpcClientResolver((s, resolvedUrl) => s.RegisterGrpcClientLoadBalancing<TService>(resolvedUrl)),
            url);
    }

    /// <summary>
    /// Registers one or more Code-First protobuf-net.Grpc clients resolved from <see cref="IConfiguration"/> and <see cref="EUrlConfiguration"/>.
    /// </summary>
    public static IServiceCollection AddCodeFirstConnectService(
        this IServiceCollection services,
        IConfiguration configuration,
        EUrlConfiguration eUrlConfiguration,
        Action<IServiceCollection, string> registerClients)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(registerClients);

        string? url = configuration.ResolveConfigValue(eUrlConfiguration);
        return services.AddConnectService(new ActionGrpcClientResolver(registerClients), url);
    }

    public static IServiceCollection AddConnectService(
        this IServiceCollection services,
        SharedGrpcClientResolver resolver,
        string? url = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resolver);

        if (!string.IsNullOrWhiteSpace(url))
            resolver.SelfRegisterGrpcClientLoadBalancing(services, url);

        return services;
    }

    public static IServiceCollection AddConnectService(
        this IServiceCollection services,
        SharedGrpcClientResolver resolver,
        IConfiguration configuration,
        EUrlConfiguration eUrlConfiguration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(configuration);

        string? url = configuration.ResolveConfigValue(eUrlConfiguration);
        if (!string.IsNullOrWhiteSpace(url))
            resolver.SelfRegisterGrpcClientLoadBalancing(services, url);

        return services;
    }

    public static IServiceCollection RegisterGrpcClientLoadBalancing<T>(
        this IServiceCollection services,
        string? url)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(services);
        if (string.IsNullOrWhiteSpace(url))
            return services;

        services.AddCodeFirstGrpcClient<T>((provider, options) => ConfigGrpcClientOptions(options, url, provider))
            .AddInterceptor(provider => CreateSharedGrpcInterceptor(provider, url));
        return services;
    }

    public static IServiceCollection RegisterGrpcClientLoadBalancing<T>(
        this IServiceCollection services,
        string? url,
        string? name)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(services);
        if (string.IsNullOrWhiteSpace(url))
            return services;

        if (!string.IsNullOrWhiteSpace(name))
        {
            services.AddCodeFirstGrpcClient<T>(
                    name,
                    (provider, options) => ConfigGrpcClientOptions(options, url, provider))
                .AddInterceptor(provider => CreateSharedGrpcInterceptor(provider, url));
        }
        else
        {
            RegisterGrpcClientLoadBalancing<T>(services, url);
        }

        return services;
    }

    public static IServiceCollection RegisterResilientGrpcClient<T>(
        this IServiceCollection services,
        string? url,
        Action<ResilientGrpcClientOptions>? configure = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new ResilientGrpcClientOptions();
        configure?.Invoke(options);

        if (string.IsNullOrWhiteSpace(url))
        {
            if (options.IsOptional)
                return services;

            throw new ArgumentException(
                $"gRPC service URL for '{typeof(T).Name}' must not be null or empty when IsOptional is false.");
        }

        string clientKey = typeof(T).FullName ?? typeof(T).Name;
        services.AddKeyedSingleton(clientKey, options);

        services.AddCodeFirstGrpcClient<T>((provider, clientOptions) => ConfigGrpcClientOptions(clientOptions, url, provider))
            .AddInterceptor(provider => new ResilientGrpcInterceptor(
                provider.GetRequiredService<ILogger<ResilientGrpcInterceptor>>(),
                provider.GetKeyedService<ResilientGrpcClientOptions>(clientKey) ?? options,
                url))
            .AddInterceptor(provider => CreateSharedGrpcInterceptor(provider, url));

        return services;
    }

    private static SharedGrpcInterceptor CreateSharedGrpcInterceptor(IServiceProvider provider, string url)
    {
        return new SharedGrpcInterceptor(
            provider.GetRequiredService<ILogger<GrpcInterceptorBase>>(),
            provider.GetRequiredService<GrpcHeaderConfig>(),
            provider.GetService<IHttpContextAccessor>(),
            provider.GetService<IOptions<NpOnGrpcOptions>>(),
            host: url);
    }

    private static void ConfigGrpcClientOptions(
        GrpcClientFactoryOptions grpcClientFactoryOptions,
        string address,
        IServiceProvider serviceProvider)
    {
        if (!address.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return;

        NpOnGrpcOptions grpcOptions = serviceProvider.GetService<IOptions<NpOnGrpcOptions>>()?.Value ?? new NpOnGrpcOptions();
        InterServiceAuthOptions authOptions = serviceProvider.GetService<IOptions<InterServiceAuthOptions>>()?.Value ?? new InterServiceAuthOptions();
        IHostEnvironment? hostEnv = serviceProvider.GetService<IHostEnvironment>();

        EInterServiceAuthMode authMode = authOptions.ResolveEffectiveAuthMode();
        string effectiveAddress = ResolveEffectiveAddress(address, authMode);

        int keepAliveDelaySec = grpcOptions.KeepAlive.PingDelaySeconds;
        int keepAliveTimeoutSec = grpcOptions.KeepAlive.PingTimeoutSeconds;
        int maxMessageSizeBytes = grpcOptions.MaxMessageSizeBytes > 0
            ? grpcOptions.MaxMessageSizeBytes
            : InterServiceAuthConfigHelper.DefaultGrpcMaxMessageSizeBytes;
        int timeoutSeconds = grpcOptions.TimeoutSeconds > 0
            ? grpcOptions.TimeoutSeconds
            : InterServiceAuthConfigHelper.DefaultGrpcTimeoutSeconds;
        int maxConnectionsPerServer = grpcOptions.MaxConnectionsPerServer > 0
            ? grpcOptions.MaxConnectionsPerServer
            : InterServiceAuthConfigHelper.DefaultGrpcMaxConnectionsPerServer;

        var socketsHttpHandler = new SocketsHttpHandler
        {
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            EnableMultipleHttp2Connections = true,
            EnableMultipleHttp3Connections = authMode != EInterServiceAuthMode.ServiceMesh,
            MaxConnectionsPerServer = maxConnectionsPerServer,
            ConnectTimeout = TimeSpan.FromSeconds(
                Math.Min(timeoutSeconds, InterServiceAuthConfigHelper.DefaultGrpcConnectTimeoutSeconds))
        };

        if (keepAliveDelaySec > 0)
            socketsHttpHandler.KeepAlivePingDelay = TimeSpan.FromSeconds(keepAliveDelaySec);
        if (keepAliveTimeoutSec > 0)
            socketsHttpHandler.KeepAlivePingTimeout = TimeSpan.FromSeconds(keepAliveTimeoutSec);

        var certService = serviceProvider.GetService<IInterServiceCertificateService>();

        if (authMode == EInterServiceAuthMode.Mtls)
        {
            socketsHttpHandler.PooledConnectionLifetime = TimeSpan.FromMinutes(15);
            X509Certificate2? clientCert = certService?.GetClientCertificate();
            if (clientCert != null)
            {
                socketsHttpHandler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
            }

            socketsHttpHandler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                ValidateServerCertWithServiceOrTrustStore(cert, certService, grpcOptions, hostEnv);
        }
        else if (authMode == EInterServiceAuthMode.Jwt)
        {
            // Bug 2 Fix: NEVER bypass TLS validation unconditionally in Jwt mode.
            // Validate via configured CA trust store or system CA store; dev bypass requires explicit opt-in + Development env.
            if (certService?.GetCACertificate() != null)
            {
                socketsHttpHandler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    ValidateServerCertWithServiceOrTrustStore(cert, certService, grpcOptions, hostEnv);
            }
            else if (grpcOptions.AllowUntrustedServerCertificatesInDev && hostEnv?.IsDevelopment() == true)
            {
                socketsHttpHandler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
            }
            // Otherwise leave RemoteCertificateValidationCallback null so SslStream enforces OS/container CA trust store.
        }

        MethodConfig methodConfig = BuildDefaultMethodConfig(grpcOptions);

        grpcClientFactoryOptions.Address = new Uri(effectiveAddress);
        grpcClientFactoryOptions.ChannelOptionsActions.Add(option =>
        {
            option.HttpHandler = socketsHttpHandler;
            option.MaxReceiveMessageSize = maxMessageSizeBytes;
            option.MaxSendMessageSize = maxMessageSizeBytes;
            if (authMode != EInterServiceAuthMode.Mtls && effectiveAddress.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                option.Credentials = ChannelCredentials.Insecure;
                option.UnsafeUseInsecureChannelCallCredentials = true;
            }
            option.ServiceProvider = serviceProvider;
            option.ServiceConfig = new ServiceConfig
            {
                LoadBalancingConfigs = { new RoundRobinConfig() },
                MethodConfigs = { methodConfig }
            };
        });
    }

    internal static MethodConfig BuildDefaultMethodConfig(NpOnGrpcOptions grpcOptions)
    {
        ArgumentNullException.ThrowIfNull(grpcOptions);

        var methodConfig = new MethodConfig
        {
            Names = { MethodName.Default }
        };

        int maxAttempts = Math.Clamp(grpcOptions.MaxRetryAttempts, 1, 10);
        if (maxAttempts > 1)
        {
            int initialBackoffMs = Math.Clamp(grpcOptions.InitialRetryBackoffMs, 10, 30_000);
            int maxBackoffMs = Math.Max(initialBackoffMs, Math.Clamp(grpcOptions.MaxRetryBackoffMs, 10, 60_000));
            double multiplier = Math.Clamp(grpcOptions.RetryBackoffMultiplier, 1.0, 5.0);

            // Retry ONLY transient StatusCode.Unavailable. NEVER retry Unimplemented, InvalidArgument,
            // PermissionDenied, Unauthenticated, or Internal (contract/wire mismatches must fail fast).
            methodConfig.RetryPolicy = new RetryPolicy
            {
                MaxAttempts = maxAttempts,
                InitialBackoff = TimeSpan.FromMilliseconds(initialBackoffMs),
                MaxBackoff = TimeSpan.FromMilliseconds(maxBackoffMs),
                BackoffMultiplier = multiplier,
                RetryableStatusCodes = { StatusCode.Unavailable }
            };
        }

        return methodConfig;
    }

    private static bool ValidateServerCertWithServiceOrTrustStore(
        X509Certificate? cert,
        IInterServiceCertificateService? certService,
        NpOnGrpcOptions grpcOptions,
        IHostEnvironment? hostEnv)
    {
        if (grpcOptions.AllowUntrustedServerCertificatesInDev && hostEnv?.IsDevelopment() == true)
            return true;

        if (certService == null || cert == null)
            return false;

        if (cert is X509Certificate2 x509)
            return certService.ValidateServerCertificate(x509);

        using X509Certificate2 loaded = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return certService.ValidateServerCertificate(loaded);
    }

    private static string ResolveEffectiveAddress(string address, EInterServiceAuthMode authMode)
    {
        if (authMode == EInterServiceAuthMode.Mtls &&
            address.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + address["http://".Length..];
        }

        if (authMode == EInterServiceAuthMode.ServiceMesh &&
            address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "http://" + address["https://".Length..];
        }

        return address;
    }
}
