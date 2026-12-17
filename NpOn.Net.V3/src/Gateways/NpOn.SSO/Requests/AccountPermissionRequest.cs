using MicroServices.Account.Definitions.NpOn.AccountEnum;

namespace Controllers.NpOn.SSO.Requests;

/// <summary>
/// Request payload to add or update controller permission overrides for an account.
/// </summary>
public sealed record AccountPermissionAddOrChangeRequest
{
    public AccountPermissionAddOrChangeRequest()
    {
    }

    public Guid AccountId { get; set; }
    public AccountPermissionAddOrChangeControllerRequest[] Controllers { get; set; } = [];
}

/// <summary>
/// Controller override item inside <see cref="AccountPermissionAddOrChangeRequest"/>.
/// </summary>
public sealed record AccountPermissionAddOrChangeControllerRequest
{
    public AccountPermissionAddOrChangeControllerRequest()
    {
    }

    public string ControllerCode { get; set; } = string.Empty;
    public EPermissionAccessController AccessPermission { get; set; }
}

/// <summary>
/// Request payload to apply controller permission overrides across multiple accounts and groups.
/// </summary>
public sealed record AccountPermissionExceptionAddOrChangeManyRequest
{
    public AccountPermissionExceptionAddOrChangeManyRequest()
    {
    }

    public Guid[]? AccountIds { get; set; }
    public Guid[]? GroupIds { get; set; }
    public AccountPermissionExceptionAddOrChangeManyControllerCodeRequest[]? Controllers { get; set; }
}

/// <summary>
/// Controller override entry inside <see cref="AccountPermissionExceptionAddOrChangeManyRequest"/>.
/// </summary>
public sealed record AccountPermissionExceptionAddOrChangeManyControllerCodeRequest
{
    public AccountPermissionExceptionAddOrChangeManyControllerCodeRequest()
    {
    }

    public string ControllerCode { get; set; } = string.Empty;
    public EPermissionAccessController AccessPermission { get; set; }
}

/// <summary>
/// Request payload to migrate an account from a legacy authentication system.
/// </summary>
public sealed record AccountSyncFromOldSystemRequest
{
    public AccountSyncFromOldSystemRequest()
    {
    }

    public Guid AccountId { get; set; }
    public string Md5HashPassword { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string? FullName { get; set; }
    public string? PhoneNumber { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? AvatarUrl { get; set; }
    public EPermission? Permission { get; set; }
    public string? Email { get; set; }
    public EAccountStatus? AccountStatus { get; set; }

    public Guid? CountryId { get; set; }
    public Guid? ProvinceId { get; set; }
    public Guid? DistrictId { get; set; }
    public Guid? WardId { get; set; }
    public string? AddressLine { get; set; }
    public EAddressType? AddressType { get; set; }

    public EAccountGender? Gender { get; set; }
    public string? Occupation { get; set; }
    public string? Marital { get; set; }
    public string? Bio { get; set; }
    public string? Website { get; set; }
    public string? SocialLinks { get; set; }
    public string? IdentificationNumber { get; set; }
    public string? PassportNumber { get; set; }
    public string? TaxCode { get; set; }
    public string? CompanyName { get; set; }
    public string? CompanyAddress { get; set; }
    public DateTime? DateOfBirth { get; set; }
}
