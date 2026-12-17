using Common.Extensions.NpOn.HandleFlow;
using ProtoBuf;

namespace Common.Extensions.NpOn.CommonBaseDomain;

public interface IBaseDomain;

[ProtoContract]
public abstract record BaseDomain : BaseCtrl, IBaseDomain
{
    protected BaseDomain()
    {
    }

    [ProtoMember(1)] public override Dictionary<string, string>? FieldMap { get; set; }

    protected override void FieldMapper()
    {
        FieldMap ??= [];
    }
}
