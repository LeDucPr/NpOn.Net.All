using Common.Extensions.NpOn.CommonBaseDomain;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain;

[ProtoContract]
[ProtoInclude(100, typeof(Domains.Account))]
[ProtoInclude(200, typeof(AccountLogin))]
[ProtoInclude(300, typeof(AccountInfo))]
[ProtoInclude(400, typeof(AccountPermissionController))]
[ProtoInclude(500, typeof(AccountPermissionException))]
[ProtoInclude(600, typeof(AccountAddress))]
[ProtoInclude(700, typeof(AccountGroup))]
[ProtoInclude(800, typeof(AccountLoginHist))]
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
