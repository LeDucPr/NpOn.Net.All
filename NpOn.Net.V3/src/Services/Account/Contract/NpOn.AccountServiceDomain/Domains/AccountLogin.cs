using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;

[ProtoContract]
[TableLoader("acc_srv_account_login")]
[Saga(AutoOcc = false, EmitOutboxByDefault = false, EmitAuditByDefault = true)]
public sealed record AccountLogin : BaseAccountDomain
{
    [ProtoMember(1)]
    [Field("id")]
    [Pk("id")]
    public Guid? Id { get; set; }

    [ProtoMember(2)] [Field("acc_srv_account_id")] public Guid AccountId { get; set; }
    [ProtoMember(3)] [Field("username")] public string UserName { get; set; } = string.Empty;
    [ProtoMember(4)] [Field("password")] [SagaIgnore] public string Password { get; set; } = string.Empty;
    [ProtoMember(5)] [Field("auth_type")] public EAuthentication AuthType { get; set; }
    [ProtoMember(6)] [Field("login_type")] public ELoginType LoginType { get; set; }
    [ProtoMember(7)] [Field("permission")] public EPermission? Permission { get; set; }
    [ProtoMember(8)] [Field("full_name")] public string? FullName { get; set; }

    [ProtoMember(9)]
    [Field("phone_number")]
    [SagaMask(ESagaMaskMode.KeepLast4)]
    public string? PhoneNumber { get; set; }

    [ProtoMember(10)] [Field("device_id")] public string? DeviceId { get; set; }
    [ProtoMember(11)] [Field("token")] [SagaIgnore] public string? Token { get; set; }
    [ProtoMember(12)] [Field("refresh_token")] [SagaIgnore] public string? RefreshToken { get; set; }
    [ProtoMember(13)] [Field("created_at")] public DateTime? CreatedAt { get; set; }
    [ProtoMember(14)] [Field("updated_at")] public DateTime? UpdatedAt { get; set; }
    [ProtoMember(15)] [Field("session_id")] public string SessionId { get; set; } = string.Empty;
    [ProtoMember(16)] [Field("minute_expire")] public int MinuteExpire { get; set; }
    [ProtoMember(17)] [Field("token_status")] public ETokenStatus TokenStatus { get; set; } = ETokenStatus.Inactive;
    [ProtoMember(18)] [Field("email")] public string? Email { get; set; }
    [ProtoMember(19)] [Field("avatar_url")] public string? AvatarUrl { get; set; }
    [ProtoMember(20)] [Field("refresh_token_date")] public DateTime? RefreshTokenDate { get; set; }
    [ProtoMember(21)] [Field("last_sync_date")] public DateTime? LastSyncDate { get; set; }

    public AccountLogin()
    {
    }

    public AccountLogin(AccountLoginRModel loginRModel)
    {
        Id = loginRModel.Id ?? IndexerMode.CreateGuidV7();
        AccountId = loginRModel.AccountId;
        UserName = loginRModel.UserName;
        Password = string.Empty;
        AuthType = loginRModel.AuthType;
        LoginType = loginRModel.LoginType;
        Permission = loginRModel.Permission;
        FullName = loginRModel.FullName;
        PhoneNumber = loginRModel.PhoneNumber;
        DeviceId = loginRModel.DeviceId;
        Token = loginRModel.Token;
        RefreshToken = loginRModel.RefreshToken;
        CreatedAt = loginRModel.CreatedAt ?? DateTime.UtcNow;
        UpdatedAt = loginRModel.UpdatedAt ?? DateTime.UtcNow;
        SessionId = loginRModel.SessionId;
        MinuteExpire = loginRModel.MinuteExpire;
        TokenStatus = loginRModel.TokenStatus;
        Email = loginRModel.Email;
        AvatarUrl = loginRModel.AvatarUrl;
        RefreshTokenDate = loginRModel.RefreshTokenDate ?? DateTime.UtcNow.AddMinutes(Math.Max(5, loginRModel.MinuteExpire));
        LastSyncDate = DateTime.UtcNow;
    }

    public void Logout()
    {
        TokenStatus = ETokenStatus.Inactive;
        UpdatedAt = DateTime.UtcNow;
    }
}

[ProtoContract]
[TableLoader("acc_srv_account_login_hist")]
public sealed record AccountLoginHist : BaseAccountDomain
{
    [ProtoMember(1)] [Field("id")] [Pk("id")] public Guid Id { get; set; }
    [ProtoMember(2)] [Field("acc_srv_account_id")] public Guid AccountId { get; set; }
    [ProtoMember(3)] [Field("username")] public string UserName { get; set; } = string.Empty;
    [ProtoMember(4)] [Field("password")] [SagaIgnore] public string Password { get; set; } = string.Empty;
    [ProtoMember(5)] [Field("auth_type")] public EAuthentication AuthType { get; set; }
    [ProtoMember(6)] [Field("login_type")] public ELoginType LoginType { get; set; }
    [ProtoMember(7)] [Field("permission")] public EPermission? Permission { get; set; }
    [ProtoMember(8)] [Field("full_name")] public string? FullName { get; set; }
    [ProtoMember(9)] [Field("phone_number")] [SagaMask(ESagaMaskMode.KeepLast4)] public string? PhoneNumber { get; set; }
    [ProtoMember(10)] [Field("device_id")] public string? DeviceId { get; set; }
    [ProtoMember(11)] [Field("token")] [SagaIgnore] public string? Token { get; set; }
    [ProtoMember(12)] [Field("refresh_token")] [SagaIgnore] public string? RefreshToken { get; set; }
    [ProtoMember(13)] [Field("created_at")] public DateTime? CreatedAt { get; set; }
    [ProtoMember(14)] [Field("updated_at")] public DateTime? UpdatedAt { get; set; }
    [ProtoMember(15)] [Field("session_id")] public string SessionId { get; set; } = string.Empty;
    [ProtoMember(16)] [Field("minute_expire")] public int MinuteExpire { get; set; }
    [ProtoMember(17)] [Field("token_status")] public ETokenStatus TokenStatus { get; set; }
    [ProtoMember(18)] [Field("email")] public string? Email { get; set; }
    [ProtoMember(19)] [Field("avatar_url")] public string? AvatarUrl { get; set; }
    [ProtoMember(20)] [Field("refresh_token_date")] public DateTime? RefreshTokenDate { get; set; }
    [ProtoMember(21)] [Field("last_sync_date")] public DateTime? LastSyncDate { get; set; }

    public AccountLoginHist()
    {
    }

    public AccountLoginHist(AccountLogin login)
    {
        Id = IndexerMode.CreateGuidV7();
        AccountId = login.AccountId;
        UserName = login.UserName;
        Password = string.Empty;
        AuthType = login.AuthType;
        LoginType = login.LoginType;
        Permission = login.Permission;
        FullName = login.FullName;
        PhoneNumber = login.PhoneNumber;
        DeviceId = login.DeviceId;
        Token = login.Token;
        RefreshToken = login.RefreshToken;
        CreatedAt = login.CreatedAt ?? DateTime.UtcNow;
        UpdatedAt = DateTime.UtcNow;
        SessionId = login.SessionId;
        MinuteExpire = login.MinuteExpire;
        TokenStatus = login.TokenStatus;
        Email = login.Email;
        AvatarUrl = login.AvatarUrl;
        RefreshTokenDate = login.RefreshTokenDate ?? DateTime.UtcNow;
        LastSyncDate = DateTime.UtcNow;
    }
}
