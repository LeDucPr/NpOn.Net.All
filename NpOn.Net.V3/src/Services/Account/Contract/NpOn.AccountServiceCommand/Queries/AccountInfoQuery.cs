using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;

/// <summary>
/// Query to fetch active profile details for a single account.
/// </summary>
[ProtoContract]
public sealed record AccountInfoGetByAccountIdQuery : BaseAccountCommand
{
    [ProtoMember(1)] public string AccountId { get; set; } = string.Empty;
}

/// <summary>
/// Query to fetch active profile details for a batch of account identifiers.
/// </summary>
[ProtoContract]
public sealed record AccountInfoGetByAccountIdsQuery : BaseAccountCommand
{
    [ProtoMember(1)] public Guid[]? AccountIds { get; set; }
}
