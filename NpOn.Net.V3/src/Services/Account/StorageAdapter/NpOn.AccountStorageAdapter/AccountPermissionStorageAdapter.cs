using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using NpOn.LocalQueryCatalog;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public interface IAccountPermissionStorageAdapter
{
    Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId);

    Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId);

    Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountIdAndControllerCodes(
        string accountId,
        string[] controllerCodes);

    Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByCodes(string[]? codes);

    Task<bool> AccountPermissionExceptionDeleteOrphaned();

    Task<bool> AccountPermissionExceptionsReconcileByControllerCodes(string[] controllerCodes);
}

public sealed class AccountPermissionStorageAdapter(
    IPostgresFactoryWrapper postgresFactoryWrapper,
    ILocalQueryCatalogClient catalogClient
) : IAccountPermissionStorageAdapter
{
    public async Task<List<AccountPermissionExceptionRModel>?> AccountPermissionExceptionGetByAccountId(string accountId)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AccountPermissionServiceQueryCode.AccountExceptionControllersGetByAccountId, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("account_id", accountId)).ConfigureAwait(false);
        return result.ToList<AccountPermissionExceptionRModel>();
    }

    public async Task<bool> AccountPermissionExceptionDeleteOldVersionByHostCode(string hostCode, string versionId)
    {
        if (string.IsNullOrWhiteSpace(hostCode) || string.IsNullOrWhiteSpace(versionId))
            return false;

        var command = await catalogClient
            .GetExecCommandAsync(
                AccountPermissionServiceQueryCode.AccountExceptionControllersDeleteOldVersionByHostCode,
                EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return false;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("host_code", hostCode)
            .AddParameterValue("version_id", versionId)).ConfigureAwait(false);
        return result?.Status ?? false;
    }

    public async Task<List<AccountPermissionExceptionRModel>?>
        AccountPermissionExceptionGetByAccountIdAndControllerCodes(
            string accountId,
            string[] controllerCodes)
    {
        var command = await catalogClient
            .GetExecCommandAsync(
                AccountPermissionServiceQueryCode.AccountExceptionControllersGetByAccountIdAndControllerCodes,
                EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("account_id", accountId)
            .AddParameterValue("controller_codes", controllerCodes.AsArrayJoin())).ConfigureAwait(false);
        return result.ToList<AccountPermissionExceptionRModel>();
    }

    public async Task<List<AccountPermissionControllerRModel>?> AccountPermissionControllerGetByCodes(string[]? codes)
    {
        if (codes is not { Length: > 0 })
            return null;

        var command = await catalogClient
            .GetExecCommandAsync(AccountPermissionServiceQueryCode.AccountPermissionControllerGetByCodes, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("codes", codes.AsArrayJoin())).ConfigureAwait(false);
        if (result is not { Status: true })
            return null;

        return result.ToList<AccountPermissionControllerRModel>() ?? [];
    }

    public async Task<bool> AccountPermissionExceptionDeleteOrphaned()
    {
        var command = await catalogClient
            .GetExecCommandAsync(AccountPermissionServiceQueryCode.AccountPermissionExceptionDeleteOrphaned, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return false;

        var result = await postgresFactoryWrapper.Execute(command).ConfigureAwait(false);
        return result?.Status ?? false;
    }

    public async Task<bool> AccountPermissionExceptionsReconcileByControllerCodes(string[] controllerCodes)
    {
        if (controllerCodes is not { Length: > 0 })
            return true;

        var command = await catalogClient
            .GetExecCommandAsync(AccountPermissionServiceQueryCode.AccountPermissionExceptionsReconcile, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return false;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("controller_codes", controllerCodes.AsArrayJoin())
            .AddParameterValue("enable_access", (int)EPermissionAccessController.Enable)
            .AddParameterValue("disable_access", (int)EPermissionAccessController.Disable)).ConfigureAwait(false);
        return result?.Status ?? false;
    }
}
