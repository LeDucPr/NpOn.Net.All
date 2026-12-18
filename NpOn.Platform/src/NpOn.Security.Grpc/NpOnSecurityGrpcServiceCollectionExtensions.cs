using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NpOn.Security.Grpc.Interceptors;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;

namespace NpOn.Security.Grpc;

/// <summary>
/// Dependency injection extensions for gRPC server-side asymmetric JWT authorization and permission enforcement.
/// </summary>
public static class NpOnSecurityGrpcServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="GrpcPermissionAuthorizationInterceptor"/> globally for gRPC endpoints
    /// along with <see cref="NpOnSecurityJwtServiceCollectionExtensions.AddNpOnEdgeSecurity(IServiceCollection, IConfiguration?, string, Action{EdgeSecurityOptions}?)"/>.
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
}
