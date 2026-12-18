using Grpc.AspNetCore.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Grpc.Options;

namespace NpOn.Grpc.Extensions;

/// <summary>
/// Fluent DI extensions registering <see cref="GrpcContractVersionTelemetryInterceptor"/> for Code-First
/// gRPC Expand-and-Contract version telemetry and deprecation zero-traffic verification.
/// </summary>
public static class GrpcContractEvolutionExtensions
{
    /// <summary>
    /// Registers <see cref="GrpcContractVersionTelemetryInterceptor"/> as a singleton and attaches it to
    /// <see cref="GrpcServiceOptions.Interceptors"/> idempotently.
    /// </summary>
    public static IServiceCollection AddNpOnGrpcContractEvolutionTelemetry(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<GrpcContractVersionTelemetryInterceptor>();
        services.Configure<GrpcServiceOptions>(grpcOptions =>
        {
            if (!grpcOptions.Interceptors.Any(static r => r.Type == typeof(GrpcContractVersionTelemetryInterceptor)))
            {
                grpcOptions.Interceptors.Add<GrpcContractVersionTelemetryInterceptor>();
            }
        });

        return services;
    }

    /// <summary>
    /// Enables <see cref="GrpcContractVersionTelemetryInterceptor"/> on the gRPC server pipeline configured
    /// via <see cref="INpOnGrpcBuilder"/>.
    /// </summary>
    public static INpOnGrpcBuilder WithContractEvolutionTelemetry(this INpOnGrpcBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddNpOnGrpcContractEvolutionTelemetry();
        return builder;
    }
}
