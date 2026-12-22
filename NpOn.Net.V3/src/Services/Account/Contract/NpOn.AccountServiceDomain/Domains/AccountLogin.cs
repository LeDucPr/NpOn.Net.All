using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;

[TableLoader("acc_srv_account_login")]
[Saga(AutoOcc = false, EmitOutboxByDefault = false, EmitAuditByDefault = true)]
public sealed record AccountLogin : BaseAccountDomain
{
    [Field("id")]
    [Pk("id")]
    public Guid? Id { get; set; }

    [Field("acc_srv_account_id")] public Guid AccountId { get; set; }
    [Field("username")] public string UserName { get; set; } = string.Empty;
    [Field("password")] [SagaIgnore] public string Password { get; set; } = string.Empty;
    [Field("auth_type")] public EAuthentication AuthType { get; set; }
    [Field("login_type")] public ELoginType LoginType { get; set; }
    [Field("permission")] public EPermission? Permission { get; set; }
    [Field("full_name")] [SagaMask(ESagaMaskMode.RedactAll)] public string? FullName { get; set; }

    [Field("phone_number")]
    [SagaMask(ESagaMaskMode.KeepLast4)]
    public string? PhoneNumber { get; set; }

    [Field("device_id")] public string? DeviceId { get; set; }
    [Field("token")] [SagaIgnore] public string? Token { get; set; }
    [Field("refresh_token")] [SagaIgnore] public string? RefreshToken { get; set; }
    [Field("created_at")] public DateTime? CreatedAt { get; set; }
    [Field("updated_at")] public DateTime? UpdatedAt { get; set; }
    [Field("session_id")] public string SessionId { get; set; } = string.Empty;
    [Field("minute_expire")] public int MinuteExpire { get; set; }
    [Field("token_status")] public ETokenStatus TokenStatus { get; set; } = ETokenStatus.Inactive;
    [Field("email")] [SagaMask(ESagaMaskMode.RedactAll)] public string? Email { get; set; }
    [Field("avatar_url")] public string? AvatarUrl { get; set; }
    [Field("refresh_token_date")] public DateTime? RefreshTokenDate { get; set; }
    [Field("last_sync_date")] public DateTime? LastSyncDate { get; set; }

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

[TableLoader("acc_srv_account_login_hist")]
public sealed record AccountLoginHist : BaseAccountDomain
{
    [Field("id")] [Pk("id")] public Guid Id { get; set; }
    [Field("acc_srv_account_id")] public Guid AccountId { get; set; }
    [Field("username")] public string UserName { get; set; } = string.Empty;
    [Field("password")] [SagaIgnore] public string Password { get; set; } = string.Empty;
    [Field("auth_type")] public EAuthentication AuthType { get; set; }
    [Field("login_type")] public ELoginType LoginType { get; set; }
    [Field("permission")] public EPermission? Permission { get; set; }
    [Field("full_name")] [SagaMask(ESagaMaskMode.RedactAll)] public string? FullName { get; set; }
    [Field("phone_number")] [SagaMask(ESagaMaskMode.KeepLast4)] public string? PhoneNumber { get; set; }
    [Field("device_id")] public string? DeviceId { get; set; }
    [Field("token")] [SagaIgnore] public string? Token { get; set; }
    [Field("refresh_token")] [SagaIgnore] public string? RefreshToken { get; set; }
    [Field("created_at")] public DateTime? CreatedAt { get; set; }
    [Field("updated_at")] public DateTime? UpdatedAt { get; set; }
    [Field("session_id")] public string SessionId { get; set; } = string.Empty;
    [Field("minute_expire")] public int MinuteExpire { get; set; }
    [Field("token_status")] public ETokenStatus TokenStatus { get; set; }
    [Field("email")] [SagaMask(ESagaMaskMode.RedactAll)] public string? Email { get; set; }
    [Field("avatar_url")] public string? AvatarUrl { get; set; }
    [Field("refresh_token_date")] public DateTime? RefreshTokenDate { get; set; }
    [Field("last_sync_date")] public DateTime? LastSyncDate { get; set; }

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
