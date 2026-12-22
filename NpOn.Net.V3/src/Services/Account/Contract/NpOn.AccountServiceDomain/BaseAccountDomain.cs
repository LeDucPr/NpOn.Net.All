using Common.Extensions.NpOn.CommonBaseDomain;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain;

public abstract record BaseAccountDomain : BaseDomain
{
    protected BaseAccountDomain()
    {
    }

    public override Dictionary<string, string>? FieldMap { get; set; }

    protected override void FieldMapper()
    {
        FieldMap ??= new();
    }
}
