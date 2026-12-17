using System.ComponentModel.DataAnnotations;

namespace NpOn.Security.Jwt.Options;

/// <summary>
/// Options configuring pure V3 asymmetric JWT + JWKS validation and fail-closed edge revocation caching.
/// </summary>
public sealed record EdgeSecurityOptions
{
    public const string SectionName = "EdgeSecurity";

    [Required]
    public string Issuer { get; init; } = "https://sso.npon.local";

    [Required]
    public string Audience { get; init; } = "npon-api";

    [Required]
    public string JwksUri { get; init; } = "http://account-service.npon-apps.svc.cluster.local:40104/.well-known/jwks.json";

    public bool RequireHttpsMetadata { get; init; }
    public bool FailClosedOnStoreOutage { get; init; } = true;

    [Range(1, 86400)]
    public int MaxStaleWindowSeconds { get; init; } = 300;

    [Range(5, 86400)]
    public int JwksRefreshIntervalSeconds { get; init; } = 300;

    [Range(1, 300)]
    public int JwksRefreshCooldownSeconds { get; init; } = 15;

    [Range(1, 120)]
    public int JwksRequestTimeoutSeconds { get; init; } = 10;

    [Range(1, 86400)]
    public int KeyOverlapRetentionSeconds { get; init; } = 1800;

    [Range(100, 1_000_000)]
    public int MaxRevokedEntries { get; init; } = 100_000;

    [Range(0, 300)]
    public int ClockSkewSeconds { get; init; } = 5;

    public string[] ValidIssuers { get; init; } = [];
    public string[] ValidAudiences { get; init; } = [];
    public string[] PublicDownloadPrefixes { get; init; } = [];
    public string[] AnonymousPathPrefixes { get; init; } = ["/.well-known/jwks.json", "/healthz", "/metrics"];
}

/// <summary>
/// Options specifying default headers attached to outbound external gRPC metadata configurations.
/// </summary>
public sealed record ExternalGrpcHeaderOptions
{
    public Dictionary<string, string> DefaultHeaders { get; init; } = new();
}
