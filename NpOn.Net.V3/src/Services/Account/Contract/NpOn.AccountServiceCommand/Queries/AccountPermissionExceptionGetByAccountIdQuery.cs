using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;

/// <summary>
/// Query to retrieve explicit permission exceptions for an account.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionExceptionGetByAccountIdQuery : BaseAccountCommand
{
    public AccountPermissionExceptionGetByAccountIdQuery()
    {
    }

    [ProtoMember(1)] public string AccountId { get; set; } = string.Empty;
}
