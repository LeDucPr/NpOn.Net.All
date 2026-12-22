using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;

[TableLoader("acc_srv_account_address")]
public sealed record AccountAddress : BaseAccountDomain
{
    [Field("id")]
    [Pk("id")]
    public Guid Id { get; set; }

    [Field("acc_srv_account_id")] public Guid AccountId { get; set; }
    [Field("country_id")] public Guid? CountryId { get; set; }
    [Field("province_id")] public Guid? ProvinceId { get; set; }
    [Field("district_id")] public Guid? DistrictId { get; set; }
    [Field("ward_id")] public Guid? WardId { get; set; }
    [Field("address_line")] [SagaMask(ESagaMaskMode.RedactAll)] public string? AddressLine { get; set; }
    [Field("address_type")] public EAddressType AddressType { get; set; }
    [Field("created_at")] public DateTime? CreatedAt { get; set; }
    [Field("updated_at")] public DateTime? UpdatedAt { get; set; }

    public AccountAddress()
    {
    }

    public AccountAddress(AccountAddressAddOrChangeCommand command)
    {
        Id = IndexerMode.CreateGuidV7();
        AccountId = command.AccountId.AsDefaultGuid();
        CountryId = command.CountryId;
        ProvinceId = command.ProvinceId;
        DistrictId = command.DistrictId;
        WardId = command.WardId;
        AddressLine = command.AddressLine;
        AddressType = command.AddressType;
        UpdatedAt = DateTime.UtcNow;
        CreatedAt = DateTime.UtcNow;
    }

    public AccountAddress(AccountAddressRModel model)
    {
        Id = model.Id;
        AccountId = model.AccountId.AsDefaultGuid();
        CountryId = model.CountryId;
        ProvinceId = model.ProvinceId;
        DistrictId = model.DistrictId;
        WardId = model.WardId;
        AddressLine = model.AddressLine;
        AddressType = model.AddressType;
        CreatedAt = model.CreatedAt;
        UpdatedAt = model.UpdatedAt;
    }

    public AccountAddress(AccountSyncFromOldSystemCommand command)
    {
        Id = IndexerMode.CreateGuidV7();
        Change(command);
    }

    public AccountAddress(AccountInfoAddOrChangeCommand command)
    {
        Id = IndexerMode.CreateGuidV7();
        AccountId = command.AccountId.AsDefaultGuid();
        CountryId = command.CountryId;
        ProvinceId = command.ProvinceId;
        DistrictId = command.DistrictId;
        WardId = command.WardId;
        AddressLine = command.AddressLine;
        AddressType = EAddressType.Default;
        CreatedAt = DateTime.UtcNow;
        UpdatedAt = DateTime.UtcNow;
    }

    public void Change(AccountSyncFromOldSystemCommand command)
    {
        AccountId = command.AccountId.AsDefaultGuid();
        CountryId = command.CountryId;
        ProvinceId = command.ProvinceId;
        DistrictId = command.DistrictId;
        WardId = command.WardId;
        AddressLine = command.AddressLine;
        AddressType = command.AddressType;
        CreatedAt = command.CreatedAt ?? DateTime.UtcNow;
        UpdatedAt = DateTime.UtcNow;
    }

    public void ChangeAddressType(EAddressType? addressType = null)
    {
        AddressType = addressType ?? EAddressType.Other;
        UpdatedAt = DateTime.UtcNow;
    }
}
