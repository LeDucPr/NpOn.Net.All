using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;

/// <summary>
/// Command to register or update a controller endpoint permission definition.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionControllerAddOrChangeCommand : BaseAccountCommand
{
    public AccountPermissionControllerAddOrChangeCommand()
    {
    }

    [ProtoMember(1)] public string HostCode { get; set; } = string.Empty;
    [ProtoMember(2)] public Guid VersionId { get; set; }
    [ProtoMember(3)] public string ControllerName { get; set; } = string.Empty;
    public string Code => ControllerName;
    [ProtoMember(4)] public EPermission Permission { get; set; }
    [ProtoMember(5)] public string? Description { get; set; }
    [ProtoMember(6)] public EPermission? RequiredPermission { get; set; }
}

/// <summary>
/// Command to purge obsolete controller permission entries for a host and version.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand : BaseAccountCommand
{
    public AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand()
    {
    }

    [ProtoMember(1)] public string HostCode { get; set; } = string.Empty;
    [ProtoMember(2)] public Guid VersionId { get; set; }
}

/// <summary>
/// Command to add or update an explicit controller permission override for an account.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionExceptionAddOrChangeCommand : BaseAccountCommand
{
    public AccountPermissionExceptionAddOrChangeCommand()
    {
    }

    [ProtoMember(1)] public Guid AccountId { get; set; }
    [ProtoMember(2)] public string ControllerCode { get; set; } = string.Empty;
    [ProtoMember(3)] public EPermissionAccessController AccessPermission { get; set; }
}

/// <summary>
/// Command to apply permission overrides across multiple accounts and groups.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionExceptionAddOrChangeManyCommand : BaseAccountCommand
{
    public AccountPermissionExceptionAddOrChangeManyCommand()
    {
    }

    [ProtoMember(1)] public Guid[]? AccountIds { get; set; }
    [ProtoMember(2)] public Guid[]? GroupIds { get; set; }
    [ProtoMember(3)] public AccountPermissionExceptionAddOrChangeManyControllerCodeCommand[]? ControllerComponents { get; set; }
}

/// <summary>
/// Controller override entry used inside <see cref="AccountPermissionExceptionAddOrChangeManyCommand"/>.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionExceptionAddOrChangeManyControllerCodeCommand
{
    public AccountPermissionExceptionAddOrChangeManyControllerCodeCommand()
    {
    }

    [ProtoMember(1)] public string ControllerCode { get; set; } = string.Empty;
    [ProtoMember(2)] public EPermissionAccessController AccessPermission { get; set; }
}

/// <summary>
/// Command to synchronize an account, profile, and address from a legacy system.
/// </summary>
[ProtoContract]
public sealed record AccountSyncFromOldSystemCommand : BaseAccountCommand
{
    public AccountSyncFromOldSystemCommand()
    {
    }

    [ProtoMember(1)] public Guid AccountId { get; set; }
    [ProtoMember(2)] public string UserName { get; set; } = string.Empty;
    [ProtoMember(3)] public string HashPassword { get; set; } = string.Empty;
    [ProtoMember(4)] public string? FullName { get; set; }
    [ProtoMember(5)] public string? PhoneNumber { get; set; }
    [ProtoMember(6)] public DateTime? CreatedAt { get; set; }
    [ProtoMember(7)] public string? AvatarUrl { get; set; }
    [ProtoMember(8)] public EPermission? Permission { get; set; }
    [ProtoMember(9)] public string? Email { get; set; }
    [ProtoMember(10)] public EAccountStatus? AccountStatus { get; set; }

    [ProtoMember(11)] public Guid? CountryId { get; set; }
    [ProtoMember(12)] public Guid? ProvinceId { get; set; }
    [ProtoMember(13)] public Guid? DistrictId { get; set; }
    [ProtoMember(14)] public Guid? WardId { get; set; }
    [ProtoMember(15)] public string? AddressLine { get; set; }
    [ProtoMember(16)] public EAddressType AddressType { get; set; }

    [ProtoMember(17)] public EAccountGender? Gender { get; set; }
    [ProtoMember(18)] public string? Occupation { get; set; }
    [ProtoMember(19)] public string? Marital { get; set; }
    [ProtoMember(20)] public string? Bio { get; set; }
    [ProtoMember(21)] public string? Website { get; set; }
    [ProtoMember(22)] public string? SocialLinks { get; set; }
    [ProtoMember(23)] public string? IdentificationNumber { get; set; }
    [ProtoMember(24)] public string? PassportNumber { get; set; }
    [ProtoMember(25)] public string? TaxCode { get; set; }
    [ProtoMember(26)] public string? CompanyName { get; set; }
    [ProtoMember(27)] public string? CompanyAddress { get; set; }
    [ProtoMember(28)] public DateTime? DateOfBirth { get; set; }
}
