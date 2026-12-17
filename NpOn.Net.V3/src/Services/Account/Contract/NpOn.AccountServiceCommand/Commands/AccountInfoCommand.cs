using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;

/// <summary>
/// Command to create or update account profile and default address details.
/// </summary>
[ProtoContract]
public sealed record AccountInfoAddOrChangeCommand : BaseAccountCommand
{
    public AccountInfoAddOrChangeCommand()
    {
    }

    [ProtoMember(1)] public string AccountId { get; set; } = string.Empty;
    [ProtoMember(6)] public string? FullName { get; set; }
    [ProtoMember(7)] public DateTime? DateOfBirth { get; set; }
    [ProtoMember(8)] public EAccountGender? Gender { get; set; }
    [ProtoMember(10)] public string? Occupation { get; set; }
    [ProtoMember(11)] public string? MaritalStatus { get; set; }
    [ProtoMember(12)] public string? Bio { get; set; }
    [ProtoMember(13)] public string? Website { get; set; }
    [ProtoMember(14)] public string? SocialLinks { get; set; }
    [ProtoMember(15)] public string? IdentificationNumber { get; set; }
    [ProtoMember(16)] public string? PassportNumber { get; set; }
    [ProtoMember(17)] public string? TaxCode { get; set; }
    [ProtoMember(18)] public string? CompanyName { get; set; }
    [ProtoMember(19)] public string? CompanyAddress { get; set; }

    [ProtoMember(21)] public Guid? CountryId { get; set; }
    [ProtoMember(22)] public Guid? ProvinceId { get; set; }
    [ProtoMember(23)] public Guid? DistrictId { get; set; }
    [ProtoMember(24)] public Guid? WardId { get; set; }
    [ProtoMember(25)] public string? AddressLine { get; set; }
}
