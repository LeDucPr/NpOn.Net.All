using MicroServices.Account.Definitions.NpOn.AccountEnum;

namespace Controllers.NpOn.SSO.Requests;

/// <summary>
/// Request payload to create or update an account group and its members.
/// </summary>
public sealed record AccountGroupAddOrChangeRequest
{
    public AccountGroupAddOrChangeRequest()
    {
    }

    public Guid? GroupId { get; set; }
    public Guid Leader { get; set; }
    public Guid[]? Members { get; set; }
    public string? GroupName { get; set; }
    public EAccountGroupType[]? GroupTypes { get; set; }
}

/// <summary>
/// Request payload to clone an existing account group into target configurations.
/// </summary>
public sealed record AccountGroupCopyRequest
{
    public AccountGroupCopyRequest()
    {
    }

    public Guid GroupIdNeedCopy { get; set; }
    public AccountGroupCopyComponentRequest[] Components { get; set; } = [];
}

/// <summary>
/// Target group configuration entry inside <see cref="AccountGroupCopyRequest"/>.
/// </summary>
public sealed record AccountGroupCopyComponentRequest
{
    public AccountGroupCopyComponentRequest()
    {
    }

    public Guid Leader { get; set; }
    public string? GroupName { get; set; }
    public Guid[]? MemberExcludes { get; set; }
    public Guid[]? MemberAdds { get; set; }
    public EAccountGroupType[] GroupTypes { get; set; } = [];
}

/// <summary>
/// Request payload to delete an account group or specific group members.
/// </summary>
public sealed record AccountGroupDeleteRequest
{
    public AccountGroupDeleteRequest()
    {
    }

    public Guid GroupId { get; set; }
    public Guid Leader { get; set; }
    public Guid[]? Members { get; set; }
    public string? GroupName { get; set; }
}
