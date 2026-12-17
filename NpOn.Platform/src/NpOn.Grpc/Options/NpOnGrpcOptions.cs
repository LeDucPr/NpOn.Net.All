using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NpOn.Grpc.Auth;

namespace NpOn.Grpc.Options;

public sealed record GrpcKeepAliveOptions
{
    [Range(0, 86400)]
    public int PingDelaySeconds { get; set; }

    [Range(0, 86400)]
    public int PingTimeoutSeconds { get; set; }
}

/// <summary>
/// Options configuring gRPC server/client defaults for NpOn services.
/// </summary>
public sealed record NpOnGrpcOptions
{
    public const string SectionName = "Grpc";
    public const int DefaultDnsRefreshSeconds = 30;

    public bool StandardMode { get; set; } = true;

    public bool EnableUnencrypted { get; set; }

    /// <summary>
    /// Compatibility alias for <see cref="EnableUnencrypted"/>.
    /// </summary>
    public bool EnableUnencryptedHttp2
    {
        get => EnableUnencrypted;
        set => EnableUnencrypted = value;
    }

    /// <summary>
    /// Gets or sets the maximum inbound and outbound gRPC message size in bytes.
    /// </summary>
    [Range(1024, int.MaxValue)]
    public int MaxMessageSizeBytes { get; set; } = InterServiceAuthConfigHelper.DefaultGrpcMaxMessageSizeBytes;

    /// <summary>
    /// Gets or sets the default unary call timeout in seconds.
    /// </summary>
    [Range(1, 3600)]
    public int TimeoutSeconds { get; set; } = InterServiceAuthConfigHelper.DefaultGrpcTimeoutSeconds;

    /// <summary>
    /// Gets or sets the maximum concurrent HTTP/2 connections per downstream server.
    /// </summary>
    [Range(1, 10000)]
    public int MaxConnectionsPerServer { get; set; } = InterServiceAuthConfigHelper.DefaultGrpcMaxConnectionsPerServer;

    /// <summary>
    /// Gets or sets the DNS service discovery refresh interval in seconds (must be &gt; 0).
    /// </summary>
    [Range(1, 86400)]
    public int DnsRefreshSeconds { get; set; } = DefaultDnsRefreshSeconds;

    /// <summary>
    /// Gets or sets whether protobuf-net.Grpc reflection endpoints are registered.
    /// </summary>
    public bool EnableCodeFirstReflection { get; set; } = true;

    /// <summary>
    /// Explicit opt-in to accept untrusted TLS certificates ONLY when <c>IHostEnvironment.IsDevelopment()</c> is true.
    /// Never bypasses certificate validation outside Development.
    /// </summary>
    public bool AllowUntrustedServerCertificatesInDev { get; set; }

    public GrpcKeepAliveOptions KeepAlive { get; set; } = new();
}

/// <summary>
/// Configuration options for resilient and fault-tolerant gRPC client connections.
/// </summary>
public sealed record ResilientGrpcClientOptions
{
    public bool IsOptional { get; set; } = true;
    public bool AllowGracefulDegradation { get; set; } = true;
    public bool EnableSagaOutboxFallback { get; set; }
    [Range(0, 20)]
    public int MaxRetries { get; set; } = 3;
    public Func<string, string, object?, object?>? FallbackFactory { get; set; }
    public Action<string, string, object?>? OnSagaOutboxRecorded { get; set; }
}

public sealed record InterServiceMeshOptions
{
    public string TrustDomain { get; set; } = InterServiceAuthConfigHelper.DefaultServiceMeshTrustDomain;
    public string? TrustedProxyIps { get; set; }
}

public sealed record InterServiceCertificateEndpointOptions
{
    public string? Path { get; set; }
    public string? Password { get; set; }
}

public sealed record InterServiceCertificateOptions
{
    public bool AutoGenerate { get; set; } = true;
    [Range(1, 3650)]
    public int ValidityDays { get; set; } = 90;
    public string StoragePath { get; set; } = "/certs";
    public string? ServerSanHosts { get; set; }
    public string CaPath { get; set; } = "/certs/ca.crt";
    public InterServiceCertificateEndpointOptions Client { get; set; } = new();
    public InterServiceCertificateEndpointOptions Server { get; set; } = new();
}

public sealed record InterServiceJwtOptions
{
    public string? SecretKey { get; set; }
    [Range(1, 1440)]
    public int TokenLifetimeMinutes { get; set; } = 60;
    [Range(1, 10080)]
    public int KeyRotationMinutes { get; set; } = 360;
}

/// <summary>
/// Options configuring inter-service authentication (JWT, mTLS, or ServiceMesh XFCC).
/// </summary>
public sealed record InterServiceAuthOptions
{
    public const string SectionName = "InterService";

    public EInterServiceAuthMode AuthMode { get; set; } = EInterServiceAuthMode.Jwt;
    public bool RequireAuth { get; set; } = true;
    public bool UseMtls { get; set; }
    public string? AllowedIdentities { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public InterServiceMeshOptions ServiceMesh { get; set; } = new();
    public InterServiceCertificateOptions Certificate { get; set; } = new();
    public InterServiceJwtOptions Jwt { get; set; } = new();

    public EInterServiceAuthMode ResolveEffectiveAuthMode()
    {
        if (UseMtls && AuthMode == EInterServiceAuthMode.Jwt)
            return EInterServiceAuthMode.Mtls;
        return AuthMode;
    }
}

/// <summary>
/// Fluent builder for configuring gRPC transport and interceptors.
/// </summary>
public interface INpOnGrpcBuilder
{
    IServiceCollection Services { get; }
    INpOnGrpcBuilder WithServerInterceptor<TInterceptor>() where TInterceptor : Interceptor;
}

internal sealed class NpOnGrpcBuilder(IServiceCollection services) : INpOnGrpcBuilder
{
    public IServiceCollection Services { get; } = services;

    public INpOnGrpcBuilder WithServerInterceptor<TInterceptor>() where TInterceptor : Interceptor
    {
        Services.TryAddSingleton<TInterceptor>();
        return this;
    }
}
