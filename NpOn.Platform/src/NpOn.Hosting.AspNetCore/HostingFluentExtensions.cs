using System.Text.Json.Serialization;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Hosting.AspNetCore.Options;
using NpOn.Security.Jwt;

namespace NpOn.Hosting.AspNetCore;

/// <summary>
/// Fluent DI and pipeline registration extensions for lightweight gRPC workers and HTTP edge hosts.
/// </summary>
public static class HostingFluentExtensions
{
    public static IServiceCollection AddNpOnValidatedOptions<TOptions>(
        this IServiceCollection services,
        string sectionName) where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        OptionsBuilder<TOptions> builder = services.AddOptions<TOptions>();
        if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            builder.BindConfiguration(sectionName);
        }

        builder.ValidateDataAnnotations().ValidateOnStart();
        return services;
    }

    public static IServiceCollection AddNpOnProductionSecretGuard(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment? hostEnvironment = null,
        bool? requireJwtIssuerPrivateKey = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        bool requireKey = requireJwtIssuerPrivateKey
                          ?? ProductionSecretGuard.ShouldRequireJwtIssuerPrivateKey(configuration);
        ProductionSecretGuard.ValidateOrThrow(configuration, hostEnvironment, requireKey);
        return services;
    }

    public static IServiceCollection AddNpOnGrpcWorker(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        IHostEnvironment? hostEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (configuration != null)
        {
            bool requireKey = ProductionSecretGuard.ShouldRequireJwtIssuerPrivateKey(configuration);
            ProductionSecretGuard.ValidateOrThrow(configuration, hostEnvironment, requireKey);
        }

        services.AddHttpContextAccessor();
        services.AddNpOnLogging(configuration, hostEnvironment);
        return services;
    }

    public static IServiceCollection AddNpOnHttpEdge(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        IHostEnvironment? hostEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (configuration != null)
        {
            ProductionSecretGuard.ValidateOrThrow(configuration, hostEnvironment, requireJwtIssuerPrivateKey: false);
        }

        services.AddHttpContextAccessor();
        services
            .AddNpOnLogging(configuration, hostEnvironment)
            .AddNpOnForwardedHeaders()
            .AddNpOnResponseCompression(configuration)
            .AddDefaultDataProtection(configuration)
            .AddNpOnEdgeAuthorization()
            .AddNpOnEdgeAuthentication(configuration)
            .AddNpOnCors(configuration);

        services.AddRateLimiter(CommonProgram.ConfigureDefaultRateLimiter);
        services.AddControllers().AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            options.JsonSerializerOptions.Converters.Add(new GuidEmptyAsNullConverter());
        });

        return services;
    }

    public static WebApplication UseNpOnGrpcWorker(
        this WebApplication app,
        EInterServiceIdentity[]? allowedIdentities = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.Use(async (ctx, next) =>
        {
            if (ctx.Connection.RemoteIpAddress != null)
                ctx.Items[DefaultHeaderConstant.RawRemoteIpContextItemKey] = ctx.Connection.RemoteIpAddress;
            await next().ConfigureAwait(false);
        });

        app.UseRouting();

        NpOnGrpcOptions grpcOpts = app.Services.GetService<IOptions<NpOnGrpcOptions>>()?.Value ?? new NpOnGrpcOptions();
        InterServiceAuthOptions authOpts = app.Services.GetService<IOptions<InterServiceAuthOptions>>()?.Value ?? new InterServiceAuthOptions();
        HostingAppOptions appOpts = app.Services.GetService<IOptions<HostingAppOptions>>()?.Value ?? new HostingAppOptions();

        if (grpcOpts.StandardMode)
        {
            EInterServiceAuthMode authMode = authOpts.ResolveEffectiveAuthMode();
            string trustDomain = InterServiceAuthConfigHelper.GetServiceMeshTrustDomain(authOpts);
            IReadOnlyList<string> trustedProxyIps = InterServiceAuthConfigHelper.GetTrustedProxyIps(authOpts);
            IReadOnlyList<string> resolvedIdentities =
                InterServiceAuthConfigHelper.GetAllowedIdentities(authOpts, allowedIdentities);

            app.UseGrpcServerAuth(
                requireAuth: authOpts.RequireAuth,
                authMode: authMode,
                serviceMeshTrustDomain: trustDomain,
                trustedProxyIps: trustedProxyIps,
                allowedIdentities: resolvedIdentities,
                protectAllNonAnonymousEndpoints: true);
        }

        string appName = !string.IsNullOrWhiteSpace(appOpts.Name) ? appOpts.Name : app.Environment.ApplicationName;
        app.MapGet("/", () => appName).AllowAnonymous();
        app.MapGet("/healthz", () => Results.Ok(new { status = "healthy", service = appName })).AllowAnonymous();
        return app;
    }

    public static WebApplication UseNpOnHttpEdge(
        this WebApplication app,
        Action<WebApplication>? configurePreAuth = null,
        EInterServiceIdentity[]? allowedIdentities = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.Use(async (ctx, next) =>
        {
            if (ctx.Connection.RemoteIpAddress != null)
                ctx.Items[DefaultHeaderConstant.RawRemoteIpContextItemKey] = ctx.Connection.RemoteIpAddress;
            await next().ConfigureAwait(false);
        });

        app.UseForwardedHeaders();
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["X-XSS-Protection"] = "0";
            await next().ConfigureAwait(false);
        });

        app.UseRouting();

        HostingOptions hostingOpts = app.Services.GetService<IOptions<HostingOptions>>()?.Value ?? new HostingOptions();
        HostingAppOptions appOpts = app.Services.GetService<IOptions<HostingAppOptions>>()?.Value ?? new HostingAppOptions();
        CorsOptions corsOpts = app.Services.GetService<IOptions<CorsOptions>>()?.Value ?? new CorsOptions();
        NpOnGrpcOptions grpcOpts = app.Services.GetService<IOptions<NpOnGrpcOptions>>()?.Value ?? new NpOnGrpcOptions();
        InterServiceAuthOptions authOpts = app.Services.GetService<IOptions<InterServiceAuthOptions>>()?.Value ?? new InterServiceAuthOptions();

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

        EInterServiceAuthMode authMode = authOpts.ResolveEffectiveAuthMode();
        if (authMode == EInterServiceAuthMode.Mtls)
            app.UseHttpsRedirection();

        configurePreAuth?.Invoke(app);

        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        if (grpcOpts.StandardMode)
        {
            string trustDomain = InterServiceAuthConfigHelper.GetServiceMeshTrustDomain(authOpts);
            IReadOnlyList<string> trustedProxyIps = InterServiceAuthConfigHelper.GetTrustedProxyIps(authOpts);
            IReadOnlyList<string> resolvedIdentities =
                InterServiceAuthConfigHelper.GetAllowedIdentities(authOpts, allowedIdentities);

            app.UseGrpcServerAuth(
                requireAuth: authOpts.RequireAuth,
                authMode: authMode,
                serviceMeshTrustDomain: trustDomain,
                trustedProxyIps: trustedProxyIps,
                allowedIdentities: resolvedIdentities,
                protectAllNonAnonymousEndpoints: false);
        }

        app.MapControllers();

        string appName = !string.IsNullOrWhiteSpace(appOpts.Name) ? appOpts.Name : app.Environment.ApplicationName;
        app.MapGet("/", () => appName).AllowAnonymous();
        app.MapGet("/healthz", () => Results.Ok(new { status = "healthy", service = appName })).AllowAnonymous();
        return app;
    }
}
