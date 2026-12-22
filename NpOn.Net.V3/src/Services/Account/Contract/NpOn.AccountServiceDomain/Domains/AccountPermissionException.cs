using Common.Extensions.NpOn.CommonBaseDomain.Attributes;
using Common.Extensions.NpOn.HandleFlow.Attributes;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Definitions.NpOn.AccountEnum;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;

[TableLoader("acc_srv_account_permission_exception")]
public sealed record AccountPermissionException : BaseAccountDomain
{
    [Field("acc_srv_account_id")]
    [Pk("acc_srv_account_id")]
    public Guid AccountId { get; set; }

    [Field("acc_srv_account_permission_controller_code")]
    [Pk("acc_srv_account_permission_controller_code")]
    public string ControllerCode { get; set; } = string.Empty;

    [Field("access_permission")]
    public EPermissionAccessController AccessPermission { get; set; }

    [Field("created_at")] public DateTime CreatedAt { get; set; }
    [Field("updated_at")] public DateTime? UpdatedAt { get; set; }

    public AccountPermissionException()
    {
    }

    public static AccountPermissionException FromCommands(AccountPermissionExceptionAddOrChangeCommand command)
    {
        return new AccountPermissionException
        {
            AccountId = command.AccountId,
            ControllerCode = command.ControllerCode,
            AccessPermission = command.AccessPermission,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
    }
}
