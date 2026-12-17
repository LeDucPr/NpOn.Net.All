using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;

/// <summary>
/// Query to authenticate an account and issue an access/refresh token pair.
/// </summary>
[ProtoContract]
public sealed record AccountLoginQuery : BaseAccountCommand
{
    public AccountLoginQuery()
    {
    }

    [ProtoMember(1)] public string? Email { get; set; }
    [ProtoMember(2)] public string? PhoneNumber { get; set; }
    [ProtoMember(3)] public string? UserName { get; set; }
    [ProtoMember(4)] public string? Password { get; set; }
    [ProtoMember(5)] public ELoginType? LoginType { get; set; } = ELoginType.Default;
    [ProtoMember(6)] public EAuthentication AuthType { get; set; } = EAuthentication.WebApp;
    [ProtoMember(7)] public string ClientId { get; set; } = string.Empty;
    [ProtoMember(8)] public string? Ip { get; set; }
    [ProtoMember(9)] public string? DeviceLoginInfo { get; set; }
    [ProtoMember(10)] public string? AuthenApplicationId { get; set; }
    [ProtoMember(12)] public bool IsEnableMultiDevice { get; set; }
}

/// <summary>
/// Query to rotate an active session using a refresh token.
/// </summary>
[ProtoContract]
public sealed record AccountRefreshTokenQuery : BaseAccountCommand
{
    public AccountRefreshTokenQuery()
    {
    }

    [ProtoMember(1)] public string RefreshToken { get; set; } = string.Empty;
    [ProtoMember(2)] public string? DeviceInfo { get; set; }
    [ProtoMember(3)] public ELoginType? LoginType { get; set; }
    [ProtoMember(4)] public EAuthentication AuthType { get; set; } = EAuthentication.WebApp;
    [ProtoMember(5)] public string SessionId { get; set; } = string.Empty;
}

/// <summary>
/// Query to invalidate an active account session.
/// </summary>
[ProtoContract]
[ProtoInclude(100, typeof(AccountGetLogonInfoBySessionIdQuery))]
public record AccountLogoutQuery : BaseAccountCommand
{
    public AccountLogoutQuery()
    {
    }

    [ProtoMember(1)] public string SessionId { get; set; } = string.Empty;
}

/// <summary>
/// Query to retrieve active session metadata by session identifier.
/// </summary>
[ProtoContract]
public sealed record AccountGetLogonInfoBySessionIdQuery : AccountLogoutQuery
{
    public AccountGetLogonInfoBySessionIdQuery()
    {
    }
}

/// <summary>
/// Query to validate whether an account holds effective permission for a controller endpoint.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionExceptionCachingCheckValidQuery : BaseAccountCommand
{
    public AccountPermissionExceptionCachingCheckValidQuery()
    {
    }

    [ProtoMember(1)] public string AccountId { get; set; } = string.Empty;
    [ProtoMember(2)] public string ControllerCode { get; set; } = string.Empty;
    [ProtoMember(3)] public bool IsHasBasePermission { get; set; }
}

/// <summary>
/// Cold-start snapshot hydration RPC request issued by Edge Gateways (<c>NpOn.SSO</c>)
/// on startup or broker reconnect.
/// </summary>
[ProtoContract]
public sealed record EdgeAuthSnapshotRequest : BaseAccountCommand
{
    public EdgeAuthSnapshotRequest()
    {
    }

    [ProtoMember(1)] public long? KnownCatalogVersion { get; set; }
    [ProtoMember(2)] public DateTime? SinceUtc { get; set; }
}
