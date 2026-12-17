using System.ComponentModel.DataAnnotations;

namespace NpOn.Security.Jwt.Options;

/// <summary>
/// Options configuring pure V3 asymmetric JWT + JWKS validation and fail-closed edge revocation caching.
/// </summary>
public sealed record EdgeSecurityOptions
{
    public const string SectionName = "EdgeSecurity";

    [Required]
    public string Issuer { get; set; } = "https://sso.npon.local";

    [Required]
    public string Audience { get; set; } = "npon-api";

    [Required]
    public string JwksUri { get; set; } = "http://account-service.npon-apps.svc.cluster.local:40104/.well-known/jwks.json";

    public bool RequireHttpsMetadata { get; set; }
    public bool FailClosedOnStoreOutage { get; set; } = true;

    [Range(1, 86400)]
    public int MaxStaleWindowSeconds { get; set; } = 300;

    [Range(5, 86400)]
    public int JwksRefreshIntervalSeconds { get; set; } = 300;

    [Range(1, 300)]
    public int JwksRefreshCooldownSeconds { get; set; } = 15;

    [Range(1, 120)]
    public int JwksRequestTimeoutSeconds { get; set; } = 10;

    [Range(1, 86400)]
    public int KeyOverlapRetentionSeconds { get; set; } = 1800;

    [Range(100, 1_000_000)]
    public int MaxRevokedEntries { get; set; } = 100_000;

    [Range(0, 300)]
    public int ClockSkewSeconds { get; set; } = 5;

    public string[] ValidIssuers { get; set; } = [];
    public string[] ValidAudiences { get; set; } = [];
    public string[] PublicDownloadPrefixes { get; set; } = [];
    public string[] AnonymousPathPrefixes { get; set; } = ["/.well-known/jwks.json", "/healthz", "/metrics"];
    public string? SnapshotUri { get; set; }
    public string? PermissionSyncUri { get; set; }
}

/// <summary>
/// Options specifying default headers attached to outbound external gRPC metadata configurations.
/// </summary>
public sealed record ExternalGrpcHeaderOptions
{
    public Dictionary<string, string> DefaultHeaders { get; init; } = new();
}
