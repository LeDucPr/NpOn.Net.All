using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;

/// <summary>
/// Command to register a new account.
/// </summary>
[ProtoContract]
public sealed record AccountSignupCommand : BaseAccountCommand
{
    public AccountSignupCommand()
    {
    }

    [ProtoMember(1)] public string Email { get; set; } = string.Empty;
    [ProtoMember(2)] public string PhoneNumber { get; set; } = string.Empty;
    [ProtoMember(3)] public string UserName { get; set; } = string.Empty;
    [ProtoMember(4)] public string Password { get; set; } = string.Empty;
    [ProtoMember(5)] public ELoginType? LoginType { get; set; } = ELoginType.Default;
    [ProtoMember(6)] public EAuthentication AuthType { get; set; } = EAuthentication.WebApp;
    [ProtoMember(7)] public string ClientId { get; set; } = string.Empty;
    [ProtoMember(8)] public string? SignupIp { get; set; }
    [ProtoMember(9)] public string? DeviceSignupInfo { get; set; }
    [ProtoMember(10)] public string? AuthenApplicationId { get; set; }
    [ProtoMember(11)] public string FullName { get; set; } = string.Empty;
    [ProtoMember(12)] public string? AvatarUrl { get; set; }
}

/// <summary>
/// Command to update account activation or lock status.
/// </summary>
[ProtoContract]
public sealed record AccountSetStatusCommand : BaseAccountCommand
{
    public AccountSetStatusCommand()
    {
    }

    [ProtoMember(1)] public Guid AccountId { get; set; }
    [ProtoMember(2)] public EAccountStatus AccountStatus { get; set; }
}

/// <summary>
/// Command to update an account password.
/// </summary>
[ProtoContract]
public sealed record AccountChangePasswordCommand : BaseAccountCommand
{
    public AccountChangePasswordCommand()
    {
    }

    [ProtoMember(1)] public Guid AccountId { get; set; }
    [ProtoMember(3)] public string NewPassword { get; set; } = string.Empty;
}
