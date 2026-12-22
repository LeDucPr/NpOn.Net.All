using System.Globalization;
using System.Threading.RateLimiting;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Logging;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Hosting.AspNetCore.Options;
using NpOn.Security.Jwt;
using NpOn.Hosting.AspNetCore.Health;

namespace NpOn.Hosting.AspNetCore;

/// <summary>
/// Shared ASP.NET Core bootstrapper managing YAML + Environment configuration precedence,
/// <c>IOptions&lt;T&gt;</c> validation, inter-service auth (JWT/mTLS/ServiceMesh), dual Kestrel listeners, and pipeline orchestration.
/// </summary>
public abstract class CommonProgram
{
    public const string RateLimitPolicyAuthStrict = "auth-strict";
    public const string RateLimitPolicyApiDefault = "api-default";

    protected readonly string[] Args;
    private IWebHostEnvironment? _hostEnvironment;
    private IConfiguration? _configuration;

    protected IConfiguration? Configuration => _configuration;
    protected IWebHostEnvironment? HostEnvironment => _hostEnvironment;

    protected virtual bool UseControllers => true;
    protected virtual EInterServiceIdentity[] AllowedInterServiceIdentities => [];

    protected CommonProgram(string[] args)
    {
        Args = args;
    }

    public WebApplication Build() => BuildHostAsync(Args).GetAwaiter().GetResult();

    protected async Task RunAsync()
    {
        WebApplication app = await BuildHostAsync(Args).ConfigureAwait(false);
        await app.RunAsync().ConfigureAwait(false);
    }

    protected internal WebApplication BuildHost(string[] args)
        => BuildHostAsync(args).GetAwaiter().GetResult();

    protected virtual WebApplicationBuilder CreateWebApplicationBuilder(string[] args)
        => UseControllers
            ? WebApplication.CreateBuilder(args)
            : WebApplication.CreateSlimBuilder(args);

    private async Task<WebApplication> BuildHostAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        WebApplicationBuilder builder = CreateDefaultBuilder(args);
        await builder.Services.AddCollectionServices(async services =>
        {
            RegisterBaseServices(services);
            await ConfigureServices(services).ConfigureAwait(false);

            InterServiceAuthOptions authOpts = BindInterServiceAuthOptions(builder.Configuration);
            if (authOpts.ResolveEffectiveAuthMode() == EInterServiceAuthMode.Mtls &&
                authOpts.Certificate.AutoGenerate)
            {
                string serviceName = builder.Configuration["App:Name"] ?? builder.Environment.ApplicationName;
                services.AddHostedService(sp => new CertificateRotationBackgroundService(
                    sp.GetRequiredService<ICertificateRotationService>(),
                    serviceName,
                    sp.GetRequiredService<ILogger<CertificateRotationBackgroundService>>()));
            }

            return services;
        }).ConfigureAwait(false);

        WebApplication app = builder.Build();
        OnHostBuilt(app);

        await app.AddAppConfig(async appConfig =>
        {
            ConfigureBasePipeline(appConfig);
            await ConfigurePipeline(appConfig).ConfigureAwait(false);
            MapPostConfigureEndpoints(appConfig);
            return appConfig;
        }).ConfigureAwait(false);

        return app;
    }

    protected virtual void OnHostBuilt(WebApplication app)
    {
    }

    private void RegisterBaseServices(IServiceCollection services)
    {
        services.AddOptions<HostingAppOptions>()
            .BindConfiguration(HostingAppOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<HostingOptions>()
            .BindConfiguration(HostingOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<NpOnGrpcOptions>()
            .BindConfiguration(NpOnGrpcOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<InterServiceAuthOptions>()
            .BindConfiguration(InterServiceAuthOptions.SectionName)
            .PostConfigure<IOptions<HostingAppOptions>>((authOpts, appOpts) =>
            {
                if (string.IsNullOrWhiteSpace(authOpts.ServiceName) && !string.IsNullOrWhiteSpace(appOpts.Value.Name))
                    authOpts.ServiceName = appOpts.Value.Name.Trim();
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddHealthChecks();
        services.AddHttpContextAccessor();
        services.AddNpOnLogging(_configuration, _hostEnvironment);

        if (UseControllers)
        {
            services
                .AddNpOnForwardedHeaders()
                .AddNpOnResponseCompression(_configuration)
                .AddDefaultDataProtection(_configuration)
                .AddNpOnCors(_configuration)
                .AddNpOnEdgeAuthorization()
                .AddNpOnEdgeAuthentication(_configuration);

            services.AddRateLimiter(ConfigureDefaultRateLimiter);
        }

#if DEBUG
        if (_configuration is not null &&
            ProductionSecretGuard.ResolveIsDevEnvironment(_configuration, _hostEnvironment))
        {
            IdentityModelEventSource.ShowPII = true;
        }
#endif

        RegisterInterServiceAuthServices(services);
    }

    private void RegisterInterServiceAuthServices(IServiceCollection services)
    {
        InterServiceAuthOptions authOpts = _configuration is not null
            ? BindInterServiceAuthOptions(_configuration)
            : new InterServiceAuthOptions();
        EInterServiceAuthMode authMode = authOpts.ResolveEffectiveAuthMode();

        if (authMode == EInterServiceAuthMode.Mtls)
        {
            string serviceName = _configuration?["App:Name"] ?? _hostEnvironment?.ApplicationName ?? string.Empty;
            string storagePath = string.IsNullOrWhiteSpace(authOpts.Certificate.StoragePath)
                ? "/certs"
                : authOpts.Certificate.StoragePath;
            string clientCertPath = authOpts.Certificate.Client.Path ?? string.Empty;
            string clientCertPassword = authOpts.Certificate.Client.Password ?? string.Empty;
            string serverCertPath = authOpts.Certificate.Server.Path ?? string.Empty;
            string serverCertPassword = authOpts.Certificate.Server.Password ?? string.Empty;
            string caCertPath = string.IsNullOrWhiteSpace(authOpts.Certificate.CaPath)
                ? "/certs/ca.crt"
                : authOpts.Certificate.CaPath;
            IReadOnlyList<string> allowedIdentities =
                InterServiceAuthConfigHelper.GetAllowedIdentities(authOpts, AllowedInterServiceIdentities);
            IReadOnlyList<string> sanHosts = InterServiceAuthConfigHelper.GetServerSanHosts(authOpts);

            services.TryAddSingleton<IInterServiceCertificateService>(sp => new InterServiceCertificateService(
                clientCertPath,
                clientCertPassword,
                serverCertPath,
                serverCertPassword,
                caCertPath,
                sp.GetService<ILogger<InterServiceCertificateService>>(),
                allowedIdentities));

            if (authOpts.Certificate.AutoGenerate)
            {
                int validityDays = authOpts.Certificate.ValidityDays > 0 ? authOpts.Certificate.ValidityDays : 90;
                string effectivePassword = !string.IsNullOrWhiteSpace(serverCertPassword)
                    ? serverCertPassword
                    : clientCertPassword;

                services.TryAddSingleton<ICertificateGenerator>(sp => new CertificateGenerator(
                    sp.GetRequiredService<ILogger<CertificateGenerator>>(),
                    storagePath));

                services.TryAddSingleton<ICertificateRotationService>(sp => new CertificateRotationService(
                    sp.GetRequiredService<ICertificateGenerator>(),
                    sp.GetRequiredService<IInterServiceCertificateService>(),
                    sp.GetRequiredService<ILogger<CertificateRotationService>>(),
                    caCertPath,
                    validityDays,
                    clientCertPath: clientCertPath,
                    serverCertPath: serverCertPath,
                    certPassword: effectivePassword,
                    additionalDnsNames: sanHosts));
            }

            ClientCertificateMode clientCertMode = UseControllers
                ? ClientCertificateMode.AllowCertificate
                : ClientCertificateMode.RequireCertificate;
            services.ApplyInterServiceMtls(clientCertMode, serviceName);
        }
        else if (authMode == EInterServiceAuthMode.ServiceMesh)
        {
            AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        }

        bool isDevelopment = _configuration != null
            ? ProductionSecretGuard.ResolveIsDevEnvironment(_configuration, _hostEnvironment)
            : _hostEnvironment?.IsDevelopment() ?? false;
        string? interServiceSecret = authOpts.Jwt.SecretKey;
        string resolvedSecret = ResolveAndValidateInterServiceSecret(isDevelopment, interServiceSecret);

        int tokenLifetimeMinutes = authOpts.Jwt.TokenLifetimeMinutes;
        int keyRotationMinutes = authOpts.Jwt.KeyRotationMinutes;
        services.TryAddSingleton<IInterServiceTokenService>(new InterServiceTokenService(
            resolvedSecret,
            tokenLifetimeMinutes > 0 ? TimeSpan.FromMinutes(tokenLifetimeMinutes) : TimeSpan.FromHours(1),
            keyRotationMinutes > 0 ? TimeSpan.FromMinutes(keyRotationMinutes) : TimeSpan.FromHours(6)));
    }

    public static string ResolveAndValidateInterServiceSecret(bool isDevelopment, string? interServiceSecret)
    {
        if (!isDevelopment &&
            (string.IsNullOrWhiteSpace(interServiceSecret) ||
             string.Equals(interServiceSecret.Trim(), InterServiceTokenService.DefaultDevPlaceholderSecret, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "InterService:Jwt:SecretKey must be explicitly configured with a non-default secret outside the Development environment.");
        }

        return string.IsNullOrWhiteSpace(interServiceSecret)
            ? InterServiceTokenService.DefaultDevPlaceholderSecret
            : interServiceSecret;
    }

    protected abstract Task ConfigureServices(IServiceCollection services);

    protected virtual void ConfigureBasePipeline(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            if (ctx.Connection.RemoteIpAddress != null)
                ctx.Items[DefaultHeaderConstant.RawRemoteIpContextItemKey] = ctx.Connection.RemoteIpAddress;
            await next().ConfigureAwait(false);
        });

        InterServiceAuthOptions authOpts = app.Services.GetService<IOptions<InterServiceAuthOptions>>()?.Value
                                           ?? new InterServiceAuthOptions();
        HostingOptions hostingOpts = app.Services.GetService<IOptions<HostingOptions>>()?.Value
                                     ?? new HostingOptions();
        HostingAppOptions appOpts = app.Services.GetService<IOptions<HostingAppOptions>>()?.Value
                                    ?? new HostingAppOptions();
        NpOnGrpcOptions grpcOpts = app.Services.GetService<IOptions<NpOnGrpcOptions>>()?.Value
                                   ?? new NpOnGrpcOptions();
        CorsOptions corsOpts = app.Services.GetService<IOptions<CorsOptions>>()?.Value
                               ?? new CorsOptions();

        EInterServiceAuthMode authMode = authOpts.ResolveEffectiveAuthMode();

        if (UseControllers)
        {
            app.UseForwardedHeaders();

            app.Use(async (ctx, next) =>
            {
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["X-Frame-Options"] = "DENY";
                ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
                ctx.Response.Headers["X-XSS-Protection"] = "0";
                await next().ConfigureAwait(false);
            });
        }

        app.UseRouting();

        if (UseControllers)
        {
            if (hostingOpts.ResponseCompression.Enabled)
                app.UseResponseCompression();

            if (!string.IsNullOrWhiteSpace(corsOpts.Policy))
            {
                app.UseCors(corsOpts.Policy.Trim());
            }
            else if (appOpts.IsDevEnvironment || app.Environment.IsDevelopment())
            {
                app.UseCors(builder => builder
                    .AllowAnyOrigin()
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .WithExposedHeaders("X-Trace-Id", "X-Correlation-Id", "X-Request-Id", "traceparent"));
            }

            if (authMode == EInterServiceAuthMode.Mtls)
            {
                app.UseHttpsRedirection();
            }
        }

        ConfigurePreAuthPipeline(app);

        if (UseControllers)
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
        }

        if (grpcOpts.StandardMode)
        {
            string trustDomain = InterServiceAuthConfigHelper.GetServiceMeshTrustDomain(authOpts);
            IReadOnlyList<string> trustedProxyIps = InterServiceAuthConfigHelper.GetTrustedProxyIps(authOpts);
            IReadOnlyList<string> allowedIdentities =
                InterServiceAuthConfigHelper.GetAllowedIdentities(authOpts, AllowedInterServiceIdentities);
            app.UseGrpcServerAuth(
                requireAuth: authOpts.RequireAuth,
                authMode: authMode,
                serviceMeshTrustDomain: trustDomain,
                trustedProxyIps: trustedProxyIps,
                allowedIdentities: allowedIdentities,
                protectAllNonAnonymousEndpoints: !UseControllers);
        }
    }

    protected virtual void MapPostConfigureEndpoints(WebApplication app)
    {
        HostingAppOptions appOpts = app.Services.GetService<IOptions<HostingAppOptions>>()?.Value
                                    ?? new HostingAppOptions();
        string appName = !string.IsNullOrWhiteSpace(appOpts.Name)
            ? appOpts.Name
            : app.Environment.ApplicationName;

        if (UseControllers)
        {
            app.MapControllers();
        }

        app.MapGet("/", () => appName).AllowAnonymous();
        app.MapNpOnHealthEndpoints(appName);
    }

    public static void ConfigureDefaultRateLimiter(RateLimiterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, cancellationToken) =>
        {
            int retryAfterSeconds = 60;
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            }

            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.HttpContext.Response.Headers["Retry-After"] =
                retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

            if (!context.HttpContext.Response.HasStarted)
            {
                context.HttpContext.Response.ContentType = "application/json";
                await context.HttpContext.Response.WriteAsync(
                    $"{{\"status\":false,\"error\":\"Too many requests. Please retry after {retryAfterSeconds} seconds.\"}}",
                    cancellationToken).ConfigureAwait(false);
            }
        };

        options.AddPolicy(RateLimitPolicyAuthStrict, httpContext =>
        {
            string partitionKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return RateLimitPartition.GetSlidingWindowLimiter(partitionKey, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
        });

        options.AddPolicy(RateLimitPolicyApiDefault, httpContext =>
        {
            string? userId = httpContext.User?.FindFirst(SecurityClaimConstants.SubClaim)?.Value
                             ?? httpContext.User?.Identity?.Name;
            string partitionKey = !string.IsNullOrWhiteSpace(userId)
                ? $"user:{userId}"
                : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

            return RateLimitPartition.GetTokenBucketLimiter(partitionKey, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 120,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                TokensPerPeriod = 120,
                AutoReplenishment = true,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
        });
    }

    protected virtual void ConfigurePreAuthPipeline(WebApplication app) { }

    protected abstract Task ConfigurePipeline(WebApplication app);

    private WebApplicationBuilder CreateDefaultBuilder(string[] args)
    {
        WebApplicationBuilder builder = CreateWebApplicationBuilder(args);
        _hostEnvironment = builder.Environment;
        _configuration = builder.Configuration;

        builder.Host.UseDefaultServiceProvider((_, options) =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

        builder.Configuration.Sources.Clear();
        string baseAppSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.yaml");
        string contentRootAppSettingsPath = Path.Combine(builder.Environment.ContentRootPath, "appsettings.yaml");
        if (File.Exists(baseAppSettingsPath) &&
            !string.Equals(
                Path.GetFullPath(baseAppSettingsPath),
                Path.GetFullPath(contentRootAppSettingsPath),
                StringComparison.OrdinalIgnoreCase))
        {
            builder.Configuration.AddYamlFile(baseAppSettingsPath, optional: true, reloadOnChange: true);
        }

        builder.Configuration
            .AddYamlFile("appsettings.yaml", optional: true, reloadOnChange: true)
            .AddEnvironmentVariables();

        if (args is { Length: > 0 })
        {
            builder.Configuration.AddCommandLine(args);
        }

        bool requireJwtIssuerPrivateKey = ProductionSecretGuard.ShouldRequireJwtIssuerPrivateKey(builder.Configuration);
        ProductionSecretGuard.ValidateOrThrow(builder.Configuration, builder.Environment, requireJwtIssuerPrivateKey);

        ConfigureKestrelListeners(builder);
        return builder;
    }

    private void ConfigureKestrelListeners(WebApplicationBuilder builder)
    {
        var hostingOpts = new HostingOptions();
        builder.Configuration.GetSection(HostingOptions.SectionName).Bind(hostingOpts);

        if (hostingOpts.HttpPort <= 0 &&
            int.TryParse(builder.Configuration["MetricsPort"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int metricsPort) &&
            metricsPort > 0)
        {
            hostingOpts.HttpPort = metricsPort;
        }

        if (hostingOpts.Port <= 0 && hostingOpts.HttpPort <= 0 && hostingOpts.PublicGrpcPort <= 0)
            return;

        InterServiceAuthOptions authOpts = BindInterServiceAuthOptions(builder.Configuration);
        EInterServiceAuthMode authMode = authOpts.ResolveEffectiveAuthMode();

        builder.Services.Configure<KestrelServerOptions>(options =>
        {
            if (hostingOpts.Port > 0)
            {
                options.ListenAnyIP(hostingOpts.Port, listenOptions =>
                {
                    listenOptions.Protocols = UseControllers ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http2;
                    if (authMode == EInterServiceAuthMode.Mtls)
                    {
                        ClientCertificateMode certMode = UseControllers
                            ? ClientCertificateMode.AllowCertificate
                            : ClientCertificateMode.RequireCertificate;
                        ApplyMtlsIfAvailable(options.ApplicationServices, listenOptions, certMode);
                    }
                });
            }

            if (UseControllers && hostingOpts.PublicGrpcPort > 0)
            {
                options.ListenAnyIP(hostingOpts.PublicGrpcPort, listenOptions =>
                {
                    listenOptions.Protocols = HttpProtocols.Http2;
                    if (authMode == EInterServiceAuthMode.Mtls)
                    {
                        ApplyMtlsIfAvailable(options.ApplicationServices, listenOptions, ClientCertificateMode.RequireCertificate);
                    }
                });
            }

            if (!UseControllers && hostingOpts.HttpPort > 0)
            {
                options.ListenAnyIP(hostingOpts.HttpPort, listenOptions =>
                {
                    listenOptions.Protocols = HttpProtocols.Http1;
                });
            }
        });
    }

    private static void ApplyMtlsIfAvailable(
        IServiceProvider? services,
        ListenOptions listenOptions,
        ClientCertificateMode certMode)
    {
        var certService = services?.GetService<IInterServiceCertificateService>();
        if (certService != null)
        {
            listenOptions.ApplyInterServiceMtls(certService, certMode);
        }
    }

    private static InterServiceAuthOptions BindInterServiceAuthOptions(IConfiguration configuration)
    {
        var authOpts = new InterServiceAuthOptions();
        configuration.GetSection(InterServiceAuthOptions.SectionName).Bind(authOpts);
        return authOpts;
    }
}
