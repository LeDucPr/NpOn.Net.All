using Common.Extensions.NpOn.CommonMode;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;

/// <summary>
/// Cross-service integration event published via Outbox when a session or token is revoked.
/// </summary>
[ProtoContract]
public sealed record SessionRevokedEvent : BaseAccountCommonEvent
{
    public SessionRevokedEvent()
    {
    }

    [ProtoMember(1)] public Guid EventId { get; set; } = IndexerMode.CreateGuidV7();
    [ProtoMember(2)] public Guid AccountId { get; set; }
    [ProtoMember(3)] public string SessionId { get; set; } = string.Empty;
    [ProtoMember(4)] public string? JwtId { get; set; }
    [ProtoMember(5)] public DateTime ExpiresUtc { get; set; }
    [ProtoMember(6)] public string Reason { get; set; } = "Logout";
    [ProtoMember(7)] public DateTime OccurredUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Cross-service integration event published via Outbox when an account is disabled or locked.
/// </summary>
[ProtoContract]
public sealed record AccountDisabledEvent : BaseAccountCommonEvent
{
    public AccountDisabledEvent()
    {
    }

    [ProtoMember(1)] public Guid EventId { get; set; } = IndexerMode.CreateGuidV7();
    [ProtoMember(2)] public Guid AccountId { get; set; }
    [ProtoMember(3)] public EAccountStatus Status { get; set; }
    [ProtoMember(4)] public bool IsDisabled { get; set; }
    [ProtoMember(5)] public DateTime OccurredUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Cross-service integration event published via Outbox when account permissions or controller catalog change.
/// </summary>
[ProtoContract]
public sealed record PermissionUpdatedEvent : BaseAccountCommonEvent
{
    public PermissionUpdatedEvent()
    {
    }

    [ProtoMember(1)] public Guid EventId { get; set; } = IndexerMode.CreateGuidV7();
    [ProtoMember(2)] public Guid? AccountId { get; set; }
    [ProtoMember(3)] public long PermissionVersion { get; set; }
    [ProtoMember(4)] public long CatalogVersion { get; set; }
    [ProtoMember(5)] public Dictionary<string, bool>? PermissionOverrides { get; set; }
    [ProtoMember(6)] public bool IsCatalogBump { get; set; }
    [ProtoMember(7)] public DateTime OccurredUtc { get; set; } = DateTime.UtcNow;
    [ProtoMember(8)] public bool IsFullAccountOverrideMap { get; set; }
}

/// <summary>
/// Legacy-compatible login audit event payload (retaining property-based record shape).
/// </summary>
[ProtoContract]
[ProtoInclude(100, typeof(AccountSaveLogoutEvent))]
public record AccountSaveLoginEvent : BaseAccountCommonEvent
{
    public AccountSaveLoginEvent()
    {
    }

    [ProtoMember(1)] public Guid? Id { get; set; }
    [ProtoMember(2)] public Guid AccountId { get; set; }
    [ProtoMember(3)] public string UserName { get; set; } = string.Empty;
    [ProtoMember(4)] public string Password { get; set; } = string.Empty;
    [ProtoMember(5)] public EAuthentication AuthType { get; set; }
    [ProtoMember(6)] public ELoginType LoginType { get; set; }
    [ProtoMember(7)] public EPermission? Permission { get; set; }
    [ProtoMember(8)] public string? FullName { get; set; }
    [ProtoMember(9)] public string? PhoneNumber { get; set; }
    [ProtoMember(10)] public string? DeviceId { get; set; }
    [ProtoMember(11)] public string? Token { get; set; }
    [ProtoMember(12)] public string? RefreshToken { get; set; }
    [ProtoMember(13)] public DateTime? CreatedAt { get; set; }
    [ProtoMember(14)] public DateTime? UpdatedAt { get; set; }
    [ProtoMember(15)] public string SessionId { get; set; } = string.Empty;
    [ProtoMember(16)] public int MinuteExpire { get; set; }
    [ProtoMember(17)] public ETokenStatus TokenStatus { get; set; } = ETokenStatus.Inactive;
    [ProtoMember(18)] public string? Email { get; set; }
    [ProtoMember(19)] public string? AvatarUrl { get; set; }
}

/// <summary>
/// Logout audit event payload.
/// </summary>
[ProtoContract]
public sealed record AccountSaveLogoutEvent : AccountSaveLoginEvent
{
    public AccountSaveLogoutEvent()
    {
    }
}
