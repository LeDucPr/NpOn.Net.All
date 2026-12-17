using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonMode;
using ProtoBuf;

namespace NpOn.Security.Jwt;

/// <summary>
/// Standard V3 asymmetric JWT claim names and authentication defaults.
/// </summary>
public static class SecurityClaimConstants
{
    public const string SubClaim = "sub";
    public const string SessionIdClaim = "sid";
    public const string JwtIdClaim = "jti";
    public const string PermissionBitmaskClaim = "perm";
    public const string PermissionVersionClaim = "perm_ver";
    public const string IssuedAtClaim = "iat";
    public const string ExpiresClaim = "exp";
    public const string IssuerClaim = "iss";
    public const string AudienceClaim = "aud";
    public const string UniqueNameClaim = "unique_name";
    public const string AuthTypeClaim = "auth_type";
    public const string LoginTypeClaim = "login_type";

    public const string HeaderLanguage = "language";
    public const string DefaultLang = "vi";
    public const int DefaultWebAppAuthType = 2;
    public const int DefaultLoginType = 1;
    public const int ActiveTokenStatus = 1;
}

/// <summary>
/// Strongly-typed Edge authentication invalidation event classification.
/// </summary>
public enum EdgeAuthInvalidationType
{
    [Display(Name = "Session Revoked")]
    SessionRevoked = 1,

    [Display(Name = "Account Disabled")]
    AccountDisabled = 2,

    [Display(Name = "Permission Updated")]
    PermissionUpdated = 3,

    [Display(Name = "Catalog Bumped")]
    CatalogBumped = 4
}

/// <summary>
/// Neutral representation of an authenticated user extracted from standard V3 JWT claims.
/// </summary>
public sealed record AuthenticatedUserInfo
{
    public AuthenticatedUserInfo()
    {
    }

    public string AccountId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public int AuthType { get; set; }
    public int LoginType { get; set; }
    public long Permission { get; set; }
    public long PermissionVersion { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string JwtId { get; set; } = string.Empty;
    public int TokenStatus { get; set; }
}

/// <summary>
/// Push invalidation event published by AccountService over RabbitMQ fanout <c>npon.edge.auth.invalidation</c>.
/// </summary>
[ProtoContract]
public sealed record EdgeAuthInvalidationEvent
{
    public EdgeAuthInvalidationEvent()
    {
    }

    [ProtoMember(1)] public Guid EventId { get; set; } = IndexerMode.CreateGuidV7();
    [ProtoMember(2)] public EdgeAuthInvalidationType EventType { get; set; }
    [ProtoMember(3)] public string? AccountId { get; set; }
    [ProtoMember(4)] public string? SessionId { get; set; }
    [ProtoMember(5)] public string? JwtId { get; set; }
    [ProtoMember(6)] public DateTime? ExpiresUtc { get; set; }
    [ProtoMember(7)] public bool? IsDisabled { get; set; }
    [ProtoMember(8)] public long? PermissionVersion { get; set; }
    [ProtoMember(9)] public long? CatalogVersion { get; set; }
    [ProtoMember(10)] public Dictionary<string, bool>? PermissionOverrides { get; set; }
    [ProtoMember(11)] public DateTime OccurredUtc { get; set; } = DateTime.UtcNow;
    [ProtoMember(12)] public bool IsFullAccountOverrideMap { get; set; }
    [ProtoMember(13)] public long? SnapshotSequence { get; set; }
}

/// <summary>
/// Single revoked session or JTI entry hydrated into the Edge L1 revocation store.
/// </summary>
[ProtoContract]
public sealed record RevokedTokenSnapshotItem
{
    public RevokedTokenSnapshotItem()
    {
    }

    [ProtoMember(1)] public string SessionOrJwtId { get; set; } = string.Empty;
    [ProtoMember(2)] public DateTime ExpiresUtc { get; set; }
}

/// <summary>
/// Per-account permission version and controller-action overrides hydrated into the Edge L1 evaluator.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionSnapshotItem
{
    public AccountPermissionSnapshotItem()
    {
    }

    [ProtoMember(1)] public string AccountId { get; set; } = string.Empty;
    [ProtoMember(2)] public long PermissionVersion { get; set; }
    [ProtoMember(3)] public Dictionary<string, bool> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Cold-start Edge auth snapshot returned by AccountService and applied atomically to Edge L1 caches.
/// </summary>
[ProtoContract]
public sealed record EdgeAuthSnapshotModel
{
    public EdgeAuthSnapshotModel()
    {
    }

    [ProtoMember(1)] public List<RevokedTokenSnapshotItem> RevokedTokens { get; set; } = [];
    [ProtoMember(2)] public List<string> DisabledAccountIds { get; set; } = [];
    [ProtoMember(3)] public long CatalogVersion { get; set; }
    [ProtoMember(4)] public List<AccountPermissionSnapshotItem> PermissionOverrides { get; set; } = [];
    [ProtoMember(5)] public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;
    [ProtoMember(6)] public long SnapshotSequence { get; set; }
}

/// <summary>
/// L1 push-revocation store checked locally at the Edge Gateway without per-request gRPC calls.
/// </summary>
public interface ITokenRevocationCache
{
    bool IsHydrated { get; }
    bool IsCapacityExceeded { get; }
    DateTimeOffset? LastSyncedUtc { get; }

    ValueTask<bool> IsRevokedAsync(string sessionOrJwtId, CancellationToken cancellationToken = default);
    ValueTask<bool> IsAccountDisabledAsync(string accountId, CancellationToken cancellationToken = default);
    ValueTask MarkRevokedAsync(string sessionOrJwtId, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default);
    ValueTask MarkAccountDisabledAsync(string accountId, bool isDisabled, CancellationToken cancellationToken = default);
    ValueTask ApplySnapshotAsync(EdgeAuthSnapshotModel snapshot, CancellationToken cancellationToken = default);

    ValueTask MarkRevokedAsync(
        string sessionOrJwtId,
        DateTimeOffset expiresUtc,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default)
        => MarkRevokedAsync(sessionOrJwtId, expiresUtc, cancellationToken);

    ValueTask MarkAccountDisabledAsync(
        string accountId,
        bool isDisabled,
        DateTimeOffset occurredUtc,
        CancellationToken cancellationToken = default)
        => MarkAccountDisabledAsync(accountId, isDisabled, cancellationToken);
}

/// <summary>
/// Edge permission evaluator enforcing fail-closed policy evaluation from JWT claims + replicated snapshots.
/// </summary>
public interface IEdgePermissionEvaluator
{
    long CatalogVersion { get; }

    ValueTask<bool> IsPermissionVersionStaleAsync(
        string accountId,
        long tokenPermissionVersion,
        CancellationToken cancellationToken = default);

    ValueTask<bool> IsAuthorizedAsync(
        string accountId,
        long basePermissionMask,
        long requiredPermissionMask,
        string controllerCode,
        long tokenPermissionVersion,
        CancellationToken cancellationToken = default);

    ValueTask<bool> IsAuthorizedAsync(
        string accountId,
        long basePermissionMask,
        long controllerPermissionMask,
        long actionPermissionMask,
        string controllerCode,
        long tokenPermissionVersion,
        CancellationToken cancellationToken = default);

    ValueTask ApplyPermissionSnapshotAsync(
        EdgeAuthSnapshotModel snapshot,
        CancellationToken cancellationToken = default);

    ValueTask InvalidateAccountAsync(
        string accountId,
        long? newPermissionVersion = null,
        IReadOnlyDictionary<string, bool>? overrides = null,
        CancellationToken cancellationToken = default);

    ValueTask InvalidateAccountAsync(
        string accountId,
        long? newPermissionVersion,
        IReadOnlyDictionary<string, bool>? overrides,
        DateTime? occurredUtc,
        bool isFullAccountOverrideMap,
        CancellationToken cancellationToken = default)
        => InvalidateAccountAsync(accountId, newPermissionVersion, overrides, cancellationToken);

    ValueTask BumpCatalogVersionAsync(
        long catalogVersion,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Receives real-time invalidation events from the Edge fanout transport and updates L1 revocation/permission state.
/// </summary>
public interface IEdgeAuthInvalidationSubscriber
{
    ValueTask HandleInvalidationAsync(
        EdgeAuthInvalidationEvent invalidationEvent,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport abstraction fetching the cold-start Edge auth snapshot without coupling <c>NpOn.Platform</c>
/// to specific RPC or broker implementations.
/// </summary>
public interface IEdgeAuthSnapshotClient
{
    Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(
        long? knownCatalogVersion = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport abstraction subscribing to real-time Edge auth invalidation events (e.g., RabbitMQ fanout)
/// without referencing broker packages from <c>NpOn.Platform</c>.
/// </summary>
public interface IEdgeAuthInvalidationTransport
{
    Task RunAsync(
        Func<EdgeAuthInvalidationEvent, CancellationToken, ValueTask> onInvalidation,
        Func<CancellationToken, Task> onResyncRequested,
        CancellationToken cancellationToken);
}

/// <summary>
/// Canonical permission catalog entry discovered from an MVC controller or gRPC service endpoint.
/// </summary>
public sealed record PermissionCatalogEntry
{
    public PermissionCatalogEntry()
    {
    }

    public string HostCode { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public long Permission { get; init; }
    public long RequiredPermission { get; init; }
    public string? Description { get; init; }
    public Guid VersionId { get; init; }
}

/// <summary>
/// Deterministic sorted content-hash permission catalog batch for a single host service.
/// </summary>
public sealed record PermissionCatalogSyncBatch
{
    public PermissionCatalogSyncBatch()
    {
    }

    public string HostCode { get; init; } = string.Empty;
    public Guid VersionId { get; init; }
    public IReadOnlyList<PermissionCatalogEntry> Entries { get; init; } = [];
}

/// <summary>
/// Transport abstraction delivering a host's sorted permission catalog batch to AccountService.
/// </summary>
public interface IPermissionCatalogSyncTransport
{
    Task<bool> SyncCatalogAsync(
        PermissionCatalogSyncBatch batch,
        CancellationToken cancellationToken = default);
}
