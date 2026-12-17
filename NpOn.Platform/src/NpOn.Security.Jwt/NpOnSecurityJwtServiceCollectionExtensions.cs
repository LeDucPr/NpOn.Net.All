using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NpOn.Grpc.Auth;
using NpOn.Security.Jwt.Interceptors;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.Jwt;

/// <summary>
/// Dependency injection extensions for pure V3 asymmetric JWKS authentication, fail-closed revocation,
/// and Edge authorization policies.
/// </summary>
public static class NpOnSecurityJwtServiceCollectionExtensions
{
    public static IServiceCollection AddNpOnEdgeSecurity(
        this IServiceCollection services,
        Action<EdgeSecurityOptions>? configure = null)
    {
        return services.AddNpOnEdgeSecurity(configuration: null, sectionName: EdgeSecurityOptions.SectionName, configure: configure);
    }

    public static IServiceCollection AddNpOnEdgeSecurity(
        this IServiceCollection services,
        IConfiguration? configuration,
        string sectionName = EdgeSecurityOptions.SectionName,
        Action<EdgeSecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        OptionsBuilder<EdgeSecurityOptions> optionsBuilder = services.AddOptions<EdgeSecurityOptions>();
        if (configuration is not null)
        {
            optionsBuilder.Bind(configuration.GetSection(sectionName));
        }
        else if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            optionsBuilder.BindConfiguration(sectionName);
        }

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();

        services.AddHttpContextAccessor();
        services.AddHttpClient(nameof(JwksKeyProvider));
        services.TryAddSingleton<IJwksKeyProvider, JwksKeyProvider>();
        services.TryAddSingleton<ITokenRevocationCache, InMemoryTokenRevocationCache>();
        services.TryAddSingleton<IEdgePermissionEvaluator, FailClosedEdgePermissionEvaluator>();
        services.TryAddSingleton<IEdgeAuthInvalidationSubscriber, EdgeAuthInvalidationSubscriber>();
        services.TryAddTransient<ContextService>();
        return services;
    }

    /// <summary>
    /// Configures pure asymmetric JWT Bearer authentication (ES256/RS256 via JWKS) for HTTP Edge Gateways.
    /// Zero HS256 symmetric fallback.
    /// </summary>
    public static IServiceCollection AddNpOnEdgeAuthentication(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<EdgeSecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddNpOnEdgeSecurity(configuration, EdgeSecurityOptions.SectionName, configure);

        services.AddAuthentication(options =>
            {
                options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer();

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<EdgeSecurityOptions>, IJwksKeyProvider>((jwtOptions, edgeOptionsAccessor, jwksProvider) =>
            {
                EdgeSecurityOptions opts = edgeOptionsAccessor.Value;
                jwtOptions.RequireHttpsMetadata = opts.RequireHttpsMetadata;
                jwtOptions.SaveToken = false;
                jwtOptions.MapInboundClaims = false;

                TokenValidationParameters parameters = ContextService.BuildValidationParameters(
                    opts,
                    signingKeys: null,
                    validateLifetime: true);
                parameters.IssuerSigningKeyResolver = (_, _, kid, _) => jwksProvider.GetSigningKeys(kid);
                jwtOptions.TokenValidationParameters = parameters;
            });

        return services;
    }

    /// <summary>
    /// Configures default Edge authorization policy requiring an authenticated JWT Bearer principal.
    /// </summary>
    public static IServiceCollection AddNpOnEdgeAuthorization(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .Build();
        });

        return services;
    }

    /// <summary>
    /// Registers <see cref="GrpcPermissionAuthorizationInterceptor"/> globally for gRPC endpoints
    /// along with <see cref="AddNpOnEdgeSecurity(IServiceCollection, IConfiguration?, string, Action{EdgeSecurityOptions}?)"/>.
    /// </summary>
    public static IServiceCollection AddNpOnGrpcAuthorization(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<EdgeSecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddNpOnEdgeSecurity(configuration, EdgeSecurityOptions.SectionName, configure);
        services.TryAddSingleton<GrpcPermissionAuthorizationInterceptor>();
        services.AddGrpc(options =>
        {
            if (!options.Interceptors.Any(static i => i.Type == typeof(GrpcPermissionAuthorizationInterceptor)))
            {
                options.Interceptors.Add<GrpcPermissionAuthorizationInterceptor>();
            }
        });

        return services;
    }

    /// <summary>
    /// Registers DAG-clean Edge auth snapshot hydration and invalidation sync services
    /// using <see cref="HttpEdgeAuthSnapshotClient"/> by default (with S2S HTTP auth)
    /// and <see cref="EdgeAuthSyncHostedService"/>.
    /// </summary>
    public static IServiceCollection AddNpOnEdgeAuthSync(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<EdgeSecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddNpOnEdgeSecurity(configuration, EdgeSecurityOptions.SectionName, configure);
        services.AddNpOnInterServiceHttpClient(HttpEdgeAuthSnapshotClient.HttpClientName);
        services.TryAddSingleton<IEdgeAuthSnapshotClient, HttpEdgeAuthSnapshotClient>();
        services.AddHostedService<EdgeAuthSyncHostedService>();
        return services;
    }

    /// <summary>
    /// Registers sorted content-hash permission catalog discovery and non-blocking startup sync
    /// using <see cref="HttpPermissionCatalogSyncTransport"/> by default (with S2S HTTP auth).
    /// </summary>
    public static IServiceCollection AddNpOnPermissionCatalogSync(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<EdgeSecurityOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddNpOnEdgeSecurity(configuration, EdgeSecurityOptions.SectionName, configure);
        services.AddNpOnInterServiceHttpClient(HttpPermissionCatalogSyncTransport.HttpClientName);
        services.TryAddSingleton<IPermissionCatalogSyncTransport, HttpPermissionCatalogSyncTransport>();
        services.TryAddSingleton<PermissionCatalogSyncService>();
        services.AddHostedService<PermissionCatalogSyncHostedService>();
        return services;
    }
}
