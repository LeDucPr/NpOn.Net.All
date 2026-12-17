namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public static class AccountCachingCode
{
    public const string PrefixCachingAccountPermissionException = "AccountPermissionService.ExceptionPermission.";
    public const string PermissionCatalogVersionKey = "AccountPermissionService.CatalogVersion";
    public const string PrefixCachingRevokedSession = "AccountAuthenticationService.RevokedSession.";
    public const string RevokedZSetKey = "AccountAuthenticationService.RevokedZSet";
    public const string RevokedExpiriesHashKey = "AccountAuthenticationService.RevokedExpiriesHash";
    public const string DisabledSetKey = "AccountAuthenticationService.DisabledSet";
    public const string PermissionOverridesHashKey = "AccountPermissionService.OverridesHash";
    public const string AccountPermissionVersionsHashKey = "AccountPermissionService.AccountVersionsHash";
    public const string ActiveSessionsPrefix = "AccountAuthenticationService.ActiveSessions.";
    public const string AccountPermissionVersionPrefix = "AccountPermissionService.AccountVersion.";
    public const string EdgeAuthSnapshotHydratedKey = "AccountAuthSnapshot.Hydrated";
    public const string EdgeAuthSnapshotSequenceKey = "AccountAuthSnapshot.Sequence";
}

public static class AuthenServiceQueryCode
{
    public const string AccountGetByUsernameAndPassword = "account_get_by_username_and_password";
    public const string AccountGetByUsernameOrPhoneNumberOrEmail = "account_get_by_username_or_phone_number_or_email";
    public const string AccountLoginInfoGetByRefreshToken = "account_login_info_get_by_refresh_token";
    public const string AccountLoginInfoGetBySessionId = "account_login_info_get_by_session_id";
    public const string AccountGetById = "account_get_by_id";
    public const string AccountGetByIds = "account_get_by_ids";
    public const string AccountGetDisabledIds = "account_get_disabled_ids";
}

public static class AccountServiceQueryCode
{
    public const string AccountInfoActiveGetByAccountId = "account_info_active_get_by_id";
    public const string AccountInfoActiveGetByAccountIds = "account_info_active_get_by_ids";
    public const string AccountAddressesGetByIds = "account_addresses_get_by_ids";
    public const string AccountAddressesDefaultGetByAccountIds = "account_addresses_default_get_by_account_ids";
}

public static class AccountPermissionServiceQueryCode
{
    public const string AccountExceptionControllersGetByAccountId = "account_exception_controller_get_by_account_id";
    public const string AccountExceptionControllersGetByAccountIdAndControllerCodes =
        "account_exception_controller_get_by_account_id_and_controller_codes";
    public const string AccountExceptionControllersDeleteOldVersionByHostCode =
        "account_exception_controller_delete_old_version_by_host_code";
    public const string AccountPermissionControllerGetByCodes =
        "account_permission_controller_get_by_codes";
    public const string AccountPermissionExceptionDeleteOrphaned =
        "account_permission_exception_delete_orphaned";
    public const string AccountPermissionExceptionsReconcile =
        "account_permission_exception_reconcile";
    public const string AccountPermissionExceptionGetAllActive =
        "account_permission_exception_get_all_active";
    public const string AccountPermissionControllerGetAll =
        "account_permission_controller_get_all";
    public const string AccountPermissionControllerGetByHostCode =
        "account_permission_controller_get_by_host_code";
}

public static class AccountGroupServiceCode
{
    public const string AccountGroupGetByGroupIds = "account_group_get_by_group_ids";
}
