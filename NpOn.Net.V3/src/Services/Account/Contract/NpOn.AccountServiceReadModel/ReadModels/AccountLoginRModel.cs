using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;

/// <summary>
/// Read model representing an account login session row from <c>acc_srv_account_login</c>.
/// </summary>
[ProtoContract]
public sealed record AccountLoginRModel : BaseAccountRModelFromGrpcTable
{
    public AccountLoginRModel()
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
    [ProtoMember(15)] public string SessionId { get; set; } = string.Empty;
    [ProtoMember(16)] public int MinuteExpire { get; set; }
    [ProtoMember(17)] public ETokenStatus TokenStatus { get; set; } = ETokenStatus.Inactive;
    [ProtoMember(18)] public string? Email { get; set; }
    [ProtoMember(19)] public string? AvatarUrl { get; set; }
    [ProtoMember(20)] public string? JwtId { get; set; }
    [ProtoMember(21)] public long PermissionVersion { get; set; } = 1;
    [ProtoMember(22)] public DateTime? RefreshTokenDate { get; set; }

    protected override void FieldMapper()
    {
        FieldMap ??= new();
        FieldMap.Add(nameof(Id), "id");
        FieldMap.Add(nameof(AccountId), "acc_srv_account_id");
        FieldMap.Add(nameof(UserName), "username");
        FieldMap.Add(nameof(FullName), "full_name");
        FieldMap.Add(nameof(PhoneNumber), "phone_number");
        FieldMap.Add(nameof(Email), "email");

        FieldMap.Add(nameof(AuthType), "auth_type");
        FieldMap.Add(nameof(LoginType), "login_type");
        FieldMap.Add(nameof(TokenStatus), "token_status");
        FieldMap.Add(nameof(Permission), "permission");
        FieldMap.Add(nameof(AvatarUrl), "avatar_url");

        FieldMap.Add(nameof(DeviceId), "device_id");
        FieldMap.Add(nameof(Token), "token");
        FieldMap.Add(nameof(RefreshToken), "refresh_token");
        FieldMap.Add(nameof(SessionId), "session_id");
        FieldMap.Add(nameof(MinuteExpire), "minute_expire");
        FieldMap.Add(nameof(RefreshTokenDate), "refresh_token_date");
    }
}

public static class AccountLoginInfoObjectExtensions
{
    public static AccountSaveLoginEvent ToLoginEvent(this AccountLoginRModel loginRModel)
    {
        return new AccountSaveLoginEvent
        {
            Id = loginRModel.Id,
            AccountId = loginRModel.AccountId,
            UserName = loginRModel.UserName,
            Password = string.Empty,
            AuthType = loginRModel.AuthType,
            LoginType = loginRModel.LoginType,
            Permission = loginRModel.Permission,
            FullName = loginRModel.FullName,
            PhoneNumber = loginRModel.PhoneNumber,
            DeviceId = loginRModel.DeviceId,
            Token = loginRModel.Token,
            RefreshToken = loginRModel.RefreshToken,
            CreatedAt = loginRModel.CreatedAt,
            UpdatedAt = loginRModel.UpdatedAt,
            SessionId = loginRModel.SessionId,
            MinuteExpire = loginRModel.MinuteExpire,
            TokenStatus = loginRModel.TokenStatus,
            Email = loginRModel.Email,
            AvatarUrl = loginRModel.AvatarUrl
        };
    }

    public static AccountSaveLogoutEvent ToLogoutEvent(this AccountLoginRModel loginRModel)
    {
        return new AccountSaveLogoutEvent
        {
            Id = loginRModel.Id,
            AccountId = loginRModel.AccountId,
            UserName = loginRModel.UserName,
            Password = string.Empty,
            AuthType = loginRModel.AuthType,
            LoginType = loginRModel.LoginType,
            Permission = loginRModel.Permission,
            FullName = loginRModel.FullName,
            PhoneNumber = loginRModel.PhoneNumber,
            DeviceId = loginRModel.DeviceId,
            Token = loginRModel.Token,
            RefreshToken = loginRModel.RefreshToken,
            CreatedAt = loginRModel.CreatedAt,
            UpdatedAt = loginRModel.UpdatedAt,
            SessionId = loginRModel.SessionId,
            MinuteExpire = loginRModel.MinuteExpire,
            TokenStatus = loginRModel.TokenStatus,
            Email = loginRModel.Email,
            AvatarUrl = loginRModel.AvatarUrl
        };
    }
}

public static class AccountSaveLoginEventExtensions
{
    public static AccountLoginRModel ToObject(this AccountSaveLoginEvent @event)
    {
        return new AccountLoginRModel
        {
            Id = @event.Id,
            AccountId = @event.AccountId,
            UserName = @event.UserName,
            Password = string.Empty,
            AuthType = @event.AuthType,
            LoginType = @event.LoginType,
            Permission = @event.Permission,
            FullName = @event.FullName,
            PhoneNumber = @event.PhoneNumber,
            DeviceId = @event.DeviceId,
            Token = @event.Token,
            RefreshToken = @event.RefreshToken,
            CreatedAt = @event.CreatedAt,
            UpdatedAt = @event.UpdatedAt,
            SessionId = @event.SessionId,
            MinuteExpire = @event.MinuteExpire,
            TokenStatus = @event.TokenStatus,
            Email = @event.Email,
            AvatarUrl = @event.AvatarUrl
        };
    }

    public static AccountLoginRModel ToObject(this AccountSaveLogoutEvent @event)
    {
        return new AccountLoginRModel
        {
            Id = @event.Id,
            AccountId = @event.AccountId,
            UserName = @event.UserName,
            Password = string.Empty,
            AuthType = @event.AuthType,
            LoginType = @event.LoginType,
            Permission = @event.Permission,
            FullName = @event.FullName,
            PhoneNumber = @event.PhoneNumber,
            DeviceId = @event.DeviceId,
            Token = @event.Token,
            RefreshToken = @event.RefreshToken,
            CreatedAt = @event.CreatedAt,
            UpdatedAt = @event.UpdatedAt,
            SessionId = @event.SessionId,
            MinuteExpire = @event.MinuteExpire,
            TokenStatus = @event.TokenStatus,
            Email = @event.Email,
            AvatarUrl = @event.AvatarUrl
        };
    }
}
