using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;

/// <summary>
/// Command to create or modify an account group and its members.
/// </summary>
[ProtoContract]
public sealed record AccountGroupAddOrChangeCommand : BaseAccountCommand
{
    public AccountGroupAddOrChangeCommand()
    {
    }

    [ProtoMember(1)] public Guid? GroupId { get; set; }
    [ProtoMember(2)] public Guid Leader { get; set; }
    [ProtoMember(3)] public Guid[]? Members { get; set; }
    [ProtoMember(4)] public string? GroupName { get; set; }
    [ProtoMember(5)] public EAccountGroupType[]? GroupTypes { get; set; }
}

/// <summary>
/// Command to clone an existing account group into one or more target group configurations.
/// </summary>
[ProtoContract]
public sealed record AccountGroupCopyCommand : BaseAccountCommand
{
    public AccountGroupCopyCommand()
    {
    }

    [ProtoMember(1)] public Guid GroupIdNeedCopy { get; set; }
    [ProtoMember(2)] public AccountGroupCopyComponentCommand[] Components { get; set; } = [];
    [ProtoMember(3)] public Guid? RequesterLeader { get; set; }
    [ProtoMember(4)] public bool IsAdmin { get; set; }
}

/// <summary>
/// Target group specification used within <see cref="AccountGroupCopyCommand"/>.
/// </summary>
[ProtoContract]
public sealed record AccountGroupCopyComponentCommand
{
    public AccountGroupCopyComponentCommand()
    {
    }

    [ProtoMember(1)] public Guid Leader { get; set; }
    [ProtoMember(2)] public string? GroupName { get; set; }
    [ProtoMember(3)] public Guid[]? MemberExcludes { get; set; }
    [ProtoMember(4)] public Guid[]? MemberAdds { get; set; }
    [ProtoMember(5)] public EAccountGroupType[] GroupTypes { get; set; } = [];
}

/// <summary>
/// Command to delete an account group or specific members from a group.
/// </summary>
[ProtoContract]
public sealed record AccountGroupDeleteCommand : BaseAccountCommand
{
    public AccountGroupDeleteCommand()
    {
    }

    [ProtoMember(1)] public Guid GroupId { get; set; }
    [ProtoMember(2)] public Guid Leader { get; set; }
    [ProtoMember(3)] public Guid[]? Members { get; set; }
    [ProtoMember(4)] public string? GroupName { get; set; }
}
