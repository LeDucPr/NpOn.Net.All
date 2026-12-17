using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore.Options;

namespace NpOn.Hosting.AspNetCore.Extensions;

public static class KestrelConfigExtensions
{
    public static IServiceCollection AddNpOnKestrel(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<NpOnKestrelOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        OptionsBuilder<NpOnKestrelOptions> kestrelOptsBuilder = services.AddOptions<NpOnKestrelOptions>();
        if (configuration is not null)
        {
            kestrelOptsBuilder.Bind(configuration.GetSection(NpOnKestrelOptions.SectionName));
        }
        else if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            kestrelOptsBuilder.BindConfiguration(NpOnKestrelOptions.SectionName);
        }

        if (configure is not null)
        {
            kestrelOptsBuilder.Configure(configure);
        }

        kestrelOptsBuilder.ValidateDataAnnotations().ValidateOnStart();

        services.AddOptions<KestrelServerOptions>()
            .Configure<IOptions<NpOnKestrelOptions>, IOptions<NpOnGrpcOptions>>((kestrel, kestrelOptsAccessor, grpcOptsAccessor) =>
            {
                NpOnKestrelOptions options = kestrelOptsAccessor.Value;
                NpOnGrpcOptions grpcOptions = grpcOptsAccessor.Value;

                long maxBodySize = options.MaxRequestBodySize > 0
                    ? options.MaxRequestBodySize
                    : (grpcOptions.MaxMessageSizeBytes > 0
                        ? grpcOptions.MaxMessageSizeBytes
                        : InterServiceAuthConfigHelper.DefaultGrpcMaxMessageSizeBytes);

                int keepAliveSeconds = options.KeepAliveTimeoutSeconds > 0
                    ? options.KeepAliveTimeoutSeconds
                    : (grpcOptions.TimeoutSeconds > 0
                        ? grpcOptions.TimeoutSeconds
                        : InterServiceAuthConfigHelper.DefaultGrpcTimeoutSeconds);

                kestrel.Limits.MaxRequestBodySize = maxBodySize;
                kestrel.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(keepAliveSeconds);

                if (options.Protocols.HasValue)
                {
                    HttpProtocols resolvedProtocols = options.Protocols.Value;
                    kestrel.ConfigureEndpointDefaults(listenOptions =>
                    {
                        listenOptions.Protocols = resolvedProtocols;
                    });
                }
            });

        return services;
    }

    public static HttpsConnectionAdapterOptions ConfigureInterServiceHttpsOptions(
        this HttpsConnectionAdapterOptions httpsOptions,
        IInterServiceCertificateService certificateService,
        ClientCertificateMode clientCertificateMode)
    {
        ArgumentNullException.ThrowIfNull(httpsOptions);
        ArgumentNullException.ThrowIfNull(certificateService);

        var serverCert = certificateService.GetServerCertificate()
                         ?? throw new InvalidOperationException(
                             "Inter-service mTLS is enabled, but the server certificate could not be loaded.");

        httpsOptions.ServerCertificate = serverCert;
        httpsOptions.ServerCertificateSelector = (_, _) => certificateService.GetServerCertificate() ?? serverCert;
        httpsOptions.ClientCertificateMode = clientCertificateMode;
        httpsOptions.AllowAnyClientCertificate();
        httpsOptions.ClientCertificateValidation = (cert, _, _) =>
            certificateService.ValidateClientCertificate(cert);
        return httpsOptions;
    }

    public static ListenOptions ApplyInterServiceMtls(
        this ListenOptions listenOptions,
        IInterServiceCertificateService certificateService,
        ClientCertificateMode clientCertificateMode)
    {
        ArgumentNullException.ThrowIfNull(listenOptions);
        ArgumentNullException.ThrowIfNull(certificateService);

        return listenOptions.UseHttps(httpsOptions =>
            httpsOptions.ConfigureInterServiceHttpsOptions(certificateService, clientCertificateMode));
    }

    public static IServiceCollection ApplyInterServiceMtls(
        this IServiceCollection services,
        ClientCertificateMode clientCertificateMode,
        string? serviceName = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<KestrelServerOptions>()
            .Configure<IInterServiceCertificateService, IServiceProvider>((options, certService, sp) =>
            {
                ICertificateRotationService? rotationService = sp.GetService<ICertificateRotationService>();
                if (rotationService != null && !string.IsNullOrWhiteSpace(serviceName))
                {
                    rotationService.EnsureCertificatesExist(serviceName);
                    certService.ReloadCertificates();
                }

                options.ConfigureHttpsDefaults(httpsOptions =>
                    httpsOptions.ConfigureInterServiceHttpsOptions(certService, clientCertificateMode));
            });

        return services;
    }
}
