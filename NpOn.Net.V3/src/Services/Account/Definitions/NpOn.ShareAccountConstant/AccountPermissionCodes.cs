namespace MicroServices.Account.Definitions.NpOn.ShareAccountConstant;

/// <summary>
/// Canonical host-agnostic logical capability codes shared across <c>NpOn.SSO</c> (Edge Gateway)
/// and <c>NpOn.AccountService</c> (gRPC microservice) so per-account <c>AccountPermissionException</c>
/// overrides evaluate consistently across both authorization layers.
/// </summary>
public static class AccountPermissionCodes
{
    public const string AccountStatusChange = "account.status.change";
    public const string AccountPasswordChange = "account.password.change";
    public const string AccountPermissionManage = "account.permission.manage";
    public const string AccountPermissionManageMany = "account.permission.manage.many";
    public const string AccountPermissionRead = "account.permission.read";

    public const string AccountInfoRead = "account.info.read";
    public const string AccountInfoReadMany = "account.info.read.many";
    public const string AccountInfoManage = "account.info.manage";
    public const string AccountAddressManage = "account.address.manage";

    public const string AccountGroupManage = "account.group.manage";
    public const string AccountGroupCopy = "account.group.copy";
    public const string AccountGroupDelete = "account.group.delete";
    public const string AccountGroupSearch = "account.group.search";
}
