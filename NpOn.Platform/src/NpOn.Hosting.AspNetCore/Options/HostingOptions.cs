using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using NpOn.Grpc.Auth;

namespace NpOn.Hosting.AspNetCore.Options;

public sealed record HostingAppOptions
{
    public const string SectionName = "App";

    public string Name { get; set; } = string.Empty;
    public bool IsDevEnvironment { get; set; }
    public bool IsStartAsync { get; set; }

    [Range(0, 32768)]
    public int WorkerThreadMin { get; set; }
}

public sealed record ResponseCompressionConfigOptions
{
    public bool Enabled { get; set; }
    public bool Extended { get; set; }
}

/// <summary>
/// Options configuring Kestrel listeners, forwarded headers, and response compression for NpOn hosts.
/// </summary>
public sealed record HostingOptions
{
    public const string SectionName = "Host";

    public string? Domain { get; set; }

    [Range(0, 65535)]
    public int Port { get; set; }

    [Range(0, 65535)]
    public int PublicGrpcPort { get; set; }

    [Range(0, 65535)]
    public int HttpPort { get; set; }

    public bool IsUseMultiDomain { get; set; }
    public string? TrustedForwardedProxies { get; set; }
    public ResponseCompressionConfigOptions ResponseCompression { get; set; } = new();
}

/// <summary>
/// Options configuring CORS policy for HTTP edge gateways.
/// </summary>
public sealed record CorsOptions
{
    public const string SectionName = "Cors";

    public string Policy { get; set; } = string.Empty;
    public string Origins { get; set; } = string.Empty;
    public string AutoAddCredential { get; set; } = string.Empty;
}

/// <summary>
/// Options configuring ASP.NET Core DataProtection key storage and automatic key generation.
/// </summary>
public sealed record DataProtectionConfigOptions
{
    public const string SectionName = "Auth:DataProtection";

    public bool AutomaticKeyGeneration { get; set; }
}

/// <summary>
/// Options for configuring Kestrel endpoint protocols and message limits.
/// </summary>
public sealed record NpOnKestrelOptions
{
    public const string SectionName = "Kestrel:EndpointDefaults";

    public HttpProtocols? Protocols { get; set; }

    [Range(1024, long.MaxValue)]
    public long MaxRequestBodySize { get; set; } = InterServiceAuthConfigHelper.DefaultGrpcMaxMessageSizeBytes;

    [Range(1, 3600)]
    public int KeepAliveTimeoutSeconds { get; set; } = InterServiceAuthConfigHelper.DefaultGrpcTimeoutSeconds;
}
