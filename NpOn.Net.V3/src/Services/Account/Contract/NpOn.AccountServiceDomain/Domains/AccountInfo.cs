using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;

[TableLoader("acc_srv_account_info")]
public sealed record AccountInfo : BaseAccountDomain
{
    [Field("id")]
    [Pk("id")]
    public Guid? Id { get; set; }

    [Field("acc_srv_account_id")] public Guid AccountId { get; set; }
    [Field("full_name")] [SagaMask(ESagaMaskMode.RedactAll)] public string? FullName { get; set; }
    [Field("date_of_birth")] [SagaMask(ESagaMaskMode.RedactAll)] public DateTime? DateOfBirth { get; set; }
    [Field("gender")] public EAccountGender? Gender { get; set; }
    [Field("occupation")] public string? Occupation { get; set; }
    [Field("marital_status")] public string? MaritalStatus { get; set; }
    [Field("bio")] public string? Bio { get; set; }
    [Field("website")] public string? Website { get; set; }
    [Field("social_links")] public string? SocialLinks { get; set; }
    [Field("identification_number")] [SagaMask(ESagaMaskMode.KeepLast4)] public string? IdentificationNumber { get; set; }
    [Field("passport_number")] [SagaMask(ESagaMaskMode.KeepLast4)] public string? PassportNumber { get; set; }
    [Field("tax_code")] [SagaMask(ESagaMaskMode.KeepLast4)] public string? TaxCode { get; set; }
    [Field("company_name")] public string? CompanyName { get; set; }
    [Field("company_address")] [SagaMask(ESagaMaskMode.RedactAll)] public string? CompanyAddress { get; set; }
    [Field("status")] public EAccountInfoStatus Status { get; set; }
    [Field("created_at")] public DateTime? CreatedAt { get; set; }
    [Field("updated_at")] public DateTime? UpdatedAt { get; set; }

    public AccountInfo()
    {
    }

    public AccountInfo(AccountInfoRModel accountInfoObj)
    {
        Id = accountInfoObj.Id;
        AccountId = accountInfoObj.AccountId;
        FullName = accountInfoObj.FullName;
        DateOfBirth = accountInfoObj.DateOfBirth;
        Gender = accountInfoObj.Gender;
        Occupation = accountInfoObj.Occupation;
        MaritalStatus = accountInfoObj.MaritalStatus;
        Bio = accountInfoObj.Bio;
        Website = accountInfoObj.Website;
        SocialLinks = accountInfoObj.SocialLinks;
        IdentificationNumber = accountInfoObj.IdentificationNumber;
        PassportNumber = accountInfoObj.PassportNumber;
        TaxCode = accountInfoObj.TaxCode;
        CompanyName = accountInfoObj.CompanyName;
        CompanyAddress = accountInfoObj.CompanyAddress;
        Status = EAccountInfoStatus.Active;
        CreatedAt = accountInfoObj.CreatedAt;
        UpdatedAt = accountInfoObj.UpdatedAt;
    }

    public AccountInfo(AccountInfoAddOrChangeCommand command)
    {
        Id = IndexerMode.CreateGuidV7();
        AccountId = Guid.Parse(command.AccountId);
        FullName = command.FullName;
        DateOfBirth = command.DateOfBirth;
        Gender = command.Gender;
        Occupation = command.Occupation;
        MaritalStatus = command.MaritalStatus;
        Bio = command.Bio;
        Website = command.Website;
        SocialLinks = command.SocialLinks;
        IdentificationNumber = command.IdentificationNumber;
        PassportNumber = command.PassportNumber;
        TaxCode = command.TaxCode;
        CompanyName = command.CompanyName;
        CompanyAddress = command.CompanyAddress;
        Status = EAccountInfoStatus.Active;
        UpdatedAt = DateTime.UtcNow;
        CreatedAt = DateTime.UtcNow;
    }

    public AccountInfo(AccountSyncFromOldSystemCommand command)
    {
        Id = IndexerMode.CreateGuidV7();
        Change(command);
    }

    public void ChangeAccountInfoStatus(EAccountInfoStatus? accountInfoStatus = null)
    {
        Status = accountInfoStatus ?? EAccountInfoStatus.Deleted;
    }

    public void Change(AccountSyncFromOldSystemCommand command)
    {
        AccountId = command.AccountId;
        FullName = command.FullName;
        DateOfBirth = command.DateOfBirth;
        Gender = command.Gender;
        Occupation = command.Occupation;
        MaritalStatus = command.Marital;
        Bio = command.Bio;
        Website = command.Website;
        SocialLinks = command.SocialLinks;
        IdentificationNumber = command.IdentificationNumber;
        PassportNumber = command.PassportNumber;
        TaxCode = command.TaxCode;
        CompanyName = command.CompanyName;
        CompanyAddress = command.CompanyAddress;
        Status = EAccountInfoStatus.Active;
        CreatedAt = command.CreatedAt;
        UpdatedAt = DateTime.UtcNow;
    }
}
