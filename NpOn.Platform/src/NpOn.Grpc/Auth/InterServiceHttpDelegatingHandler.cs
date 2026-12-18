using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Options;

namespace NpOn.Grpc.Auth;

/// <summary>
/// Outbound HTTP delegating handler attaching inter-service authentication credentials and trace headers
/// for S2S HTTP calls across <see cref="EInterServiceAuthMode.Jwt"/>, <see cref="EInterServiceAuthMode.Mtls"/>,
/// and <see cref="EInterServiceAuthMode.ServiceMesh"/>.
/// Fails closed if configured for <see cref="EInterServiceAuthMode.Jwt"/> without an <see cref="IInterServiceTokenService"/>.
/// </summary>
public sealed class InterServiceHttpDelegatingHandler(
    IOptionsMonitor<InterServiceAuthOptions>? authOptionsMonitor = null,
    IInterServiceTokenService? tokenService = null,
    IHostEnvironment? hostEnvironment = null) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        InterServiceAuthOptions authOpts = authOptionsMonitor?.CurrentValue ?? new InterServiceAuthOptions();
        EInterServiceAuthMode authMode = authOpts.ResolveEffectiveAuthMode();

        if (authMode == EInterServiceAuthMode.Jwt)
        {
            if (tokenService is null)
            {
                throw new InvalidOperationException(
                    "Inter-service HTTP authentication is configured in Jwt mode, but IInterServiceTokenService is not registered. Refusing to send an unauthenticated inter-service request.");
            }

            string serviceName = ResolveServiceName(authOpts);
            string token = tokenService.GenerateToken(serviceName);
            request.Headers.Remove(DefaultHeaderConstant.GrpcInterServiceAuthToken);
            request.Headers.TryAddWithoutValidation(DefaultHeaderConstant.GrpcInterServiceAuthToken, token);
            request.Headers.Remove(DefaultHeaderConstant.GrpcInterServiceServiceName);
            request.Headers.TryAddWithoutValidation(DefaultHeaderConstant.GrpcInterServiceServiceName, serviceName);
        }

        if (request.RequestUri?.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) == true &&
            request.Version < HttpVersion.Version20)
        {
            request.Version = HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }

        string traceId = AmbientTraceContext.CurrentTraceId;
        if (string.IsNullOrWhiteSpace(traceId) && Activity.Current is { TraceId: var actTraceId } && actTraceId != default)
            traceId = actTraceId.ToString();

        if (!string.IsNullOrWhiteSpace(traceId) && !request.Headers.Contains("X-Trace-Id"))
            request.Headers.TryAddWithoutValidation("X-Trace-Id", traceId);

        string correlationId = AmbientTraceContext.CurrentCorrelationId;
        if (!string.IsNullOrWhiteSpace(correlationId) && !request.Headers.Contains("X-Correlation-Id"))
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId);

        if (Activity.Current is { Id: { Length: > 0 } traceparent } && !request.Headers.Contains("traceparent"))
            request.Headers.TryAddWithoutValidation("traceparent", traceparent);

        return base.SendAsync(request, cancellationToken);
    }

    private string ResolveServiceName(InterServiceAuthOptions authOpts)
    {
        if (!string.IsNullOrWhiteSpace(authOpts.ServiceName))
            return authOpts.ServiceName.Trim();

        if (!string.IsNullOrWhiteSpace(hostEnvironment?.ApplicationName))
            return hostEnvironment.ApplicationName.Trim();

        return System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "NpOnService";
    }

    /// <summary>
    /// Creates a configured <see cref="SocketsHttpHandler"/> supporting mTLS client certificates,
    /// custom CA trust validation, and HTTP/2 connection pooling for inter-service HTTP clients.
    /// </summary>
    public static SocketsHttpHandler CreatePrimaryHttpHandler(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        InterServiceAuthOptions authOptions =
            serviceProvider.GetService<IOptions<InterServiceAuthOptions>>()?.Value ?? new InterServiceAuthOptions();
        NpOnGrpcOptions grpcOptions =
            serviceProvider.GetService<IOptions<NpOnGrpcOptions>>()?.Value ?? new NpOnGrpcOptions();
        IInterServiceCertificateService? certService =
            serviceProvider.GetService<IInterServiceCertificateService>();
        IHostEnvironment? hostEnv = serviceProvider.GetService<IHostEnvironment>();

        EInterServiceAuthMode authMode = authOptions.ResolveEffectiveAuthMode();
        int timeoutSeconds = grpcOptions.TimeoutSeconds > 0
            ? grpcOptions.TimeoutSeconds
            : InterServiceAuthConfigHelper.DefaultGrpcTimeoutSeconds;

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = authMode == EInterServiceAuthMode.Mtls
                ? TimeSpan.FromMinutes(15)
                : TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(
                Math.Min(timeoutSeconds, InterServiceAuthConfigHelper.DefaultGrpcConnectTimeoutSeconds))
        };

        if (authMode == EInterServiceAuthMode.Mtls)
        {
            X509Certificate2? clientCert = certService?.GetClientCertificate();
            if (clientCert is not null)
            {
                handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
            }

            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                ValidateServerCert(cert, certService, grpcOptions, hostEnv);
        }
        else if (authMode == EInterServiceAuthMode.Jwt && certService?.GetCACertificate() is not null)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                ValidateServerCert(cert, certService, grpcOptions, hostEnv);
        }
        else if (grpcOptions.AllowUntrustedServerCertificatesInDev && hostEnv?.IsDevelopment() == true)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }

        return handler;
    }

    private static bool ValidateServerCert(
        X509Certificate? cert,
        IInterServiceCertificateService? certService,
        NpOnGrpcOptions grpcOptions,
        IHostEnvironment? hostEnv)
    {
        if (grpcOptions.AllowUntrustedServerCertificatesInDev && hostEnv?.IsDevelopment() == true)
            return true;

        if (certService is null || cert is null)
            return false;

        if (cert is X509Certificate2 x509)
            return certService.ValidateServerCertificate(x509);

        using X509Certificate2 loaded = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return certService.ValidateServerCertificate(loaded);
    }
}

public static class InterServiceHttpClientExtensions
{
    public static IHttpClientBuilder AddNpOnInterServiceHttpClient(
        this IServiceCollection services,
        string clientName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);

        services.TryAddTransient<InterServiceHttpDelegatingHandler>();
        return services
            .AddHttpClient(clientName)
            .ConfigurePrimaryHttpMessageHandler(InterServiceHttpDelegatingHandler.CreatePrimaryHttpHandler)
            .AddHttpMessageHandler<InterServiceHttpDelegatingHandler>();
    }
}
