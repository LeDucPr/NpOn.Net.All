using Common.Extensions.NpOn.CommonMode;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using ProtoBuf;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;

/// <summary>
/// Read model representing a registered controller permission row from <c>acc_srv_account_permission_controller</c>.
/// </summary>
[ProtoContract]
public sealed record AccountPermissionControllerRModel : BaseAccountRModelFromGrpcTable
{
    public AccountPermissionControllerRModel()
    {
    }

    [ProtoMember(1)] public string HostCode { get; set; } = string.Empty;
    [ProtoMember(2)] public Guid VersionId { get; set; }
    [ProtoMember(3)] public string Code { get; set; } = string.Empty;
    [ProtoMember(4)] public EPermission Permission { get; set; }
    [ProtoMember(5)] public string? Description { get; set; }
    [ProtoMember(6)] public EPermission? RequiredPermission { get; set; }

    protected override void FieldMapper()
    {
        FieldMap ??= new Dictionary<string, string>();
        FieldMap.Add(nameof(HostCode), "host_code");
        FieldMap.Add(nameof(VersionId), "version_id");
        FieldMap.Add(nameof(Code), "code");
        FieldMap.Add(nameof(Permission), "permission");
        FieldMap.Add(nameof(Description), "description");
        FieldMap.Add(nameof(RequiredPermission), "required_permission");
    }

    public EPermission[] GetEnablePermissions => Permission.GetFlags();
}
