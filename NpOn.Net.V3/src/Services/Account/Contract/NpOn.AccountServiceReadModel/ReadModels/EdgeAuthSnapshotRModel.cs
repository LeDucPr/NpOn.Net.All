using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;

/// <summary>
/// Single revoked session or JWT identifier returned by <c>GetEdgeAuthSnapshotAsync</c>.
/// </summary>
[ProtoContract]
public sealed record EdgeAuthRevokedTokenRModel
{
    public EdgeAuthRevokedTokenRModel()
    {
    }

    [ProtoMember(1)] public string SessionOrJwtId { get; set; } = string.Empty;
    [ProtoMember(2)] public DateTime ExpiresUtc { get; set; }
}

/// <summary>
/// Per-account permission override snapshot returned by <c>GetEdgeAuthSnapshotAsync</c>.
/// </summary>
[ProtoContract]
public sealed record EdgeAuthPermissionOverrideRModel
{
    public EdgeAuthPermissionOverrideRModel()
    {
    }

    [ProtoMember(1)] public string AccountId { get; set; } = string.Empty;
    [ProtoMember(2)] public long PermissionVersion { get; set; }
    [ProtoMember(3)] public Dictionary<string, bool> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Cold-start Edge auth snapshot returned by <c>IAuthenticationService.GetEdgeAuthSnapshotAsync</c>
/// for hydrating <c>ITokenRevocationCache</c> and <c>IEdgePermissionEvaluator</c> in <c>NpOn.SSO</c>.
/// </summary>
[ProtoContract]
public sealed record EdgeAuthSnapshotRModel
{
    public EdgeAuthSnapshotRModel()
    {
    }

    [ProtoMember(1)] public List<EdgeAuthRevokedTokenRModel> RevokedTokens { get; set; } = [];
    [ProtoMember(2)] public List<string> DisabledAccountIds { get; set; } = [];
    [ProtoMember(3)] public long CatalogVersion { get; set; }
    [ProtoMember(4)] public List<EdgeAuthPermissionOverrideRModel> PermissionOverrides { get; set; } = [];
    [ProtoMember(5)] public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;
    [ProtoMember(6)] public long SnapshotSequence { get; set; }
}
