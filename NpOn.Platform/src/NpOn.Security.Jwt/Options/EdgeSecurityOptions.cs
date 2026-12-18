using System.ComponentModel.DataAnnotations;

namespace NpOn.Security.Jwt.Options;

/// <summary>
/// Options configuring pure V3 asymmetric JWT + JWKS validation and fail-closed edge revocation caching.
/// Properties expose mutable <c>set</c> accessors for <c>IOptions&lt;T&gt;</c> configuration binding and
/// programmatic <c>Configure(Action&lt;EdgeSecurityOptions&gt;)</c> delegates.
/// </summary>
public sealed record EdgeSecurityOptions : IValidatableObject
{
    public const string SectionName = "EdgeSecurity";

    [Required]
    public string Issuer { get; set; } = "https://sso.npon.local";

    [Required]
    public string Audience { get; set; } = "npon-api";

    /// <summary>
    /// Config-driven JWKS endpoint URI (defaults to <see cref="string.Empty"/>; no hardcoded cluster DNS).
    /// When empty and no signing keys are injected via <c>IJwksKeyProvider.UpdateKeys</c>, middleware fails closed.
    /// </summary>
    public string JwksUri { get; set; } = string.Empty;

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

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(JwksUri) &&
            (!Uri.TryCreate(JwksUri, UriKind.Absolute, out Uri? jwksUri) ||
             (!jwksUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
              !jwksUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))))
        {
            yield return new ValidationResult(
                $"JwksUri '{JwksUri}' must be a valid absolute HTTP or HTTPS URI when configured.",
                [nameof(JwksUri)]);
        }
    }
}

/// <summary>
/// Options specifying default headers attached to outbound external gRPC metadata configurations.
/// </summary>
public sealed record ExternalGrpcHeaderOptions
{
    public Dictionary<string, string> DefaultHeaders { get; init; } = new();
}
