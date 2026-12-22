using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Definitions.NpOn.AccountEnum;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;

[TableLoader("acc_srv_account_permission_controller")]
public sealed record AccountPermissionController : BaseAccountDomain
{
    [Field("host_code")]
    [Pk("host_code")]
    public string HostCode { get; set; } = string.Empty;

    [Field("version_id")] public Guid VersionId { get; set; }

    [Field("code")]
    [Pk("code")]
    public string Code { get; set; } = string.Empty;

    [Field("description")] public string? Description { get; set; }
    [Field("permission")] public EPermission Permission { get; set; }
    [Field("created_at")] public DateTime CreatedAt { get; set; }
    [Field("updated_at")] public DateTime UpdatedAt { get; set; }
    [Field("required_permission")] public EPermission? RequiredPermission { get; set; }

    public AccountPermissionController()
    {
    }

    public AccountPermissionController(AccountPermissionControllerAddOrChangeCommand command)
    {
        HostCode = command.HostCode;
        VersionId = command.VersionId;
        Code = command.Code;
        Permission = command.Permission;
        RequiredPermission = command.RequiredPermission;
        Description = command.Description;
        CreatedAt = DateTime.UtcNow;
        UpdatedAt = DateTime.UtcNow;
    }
}
