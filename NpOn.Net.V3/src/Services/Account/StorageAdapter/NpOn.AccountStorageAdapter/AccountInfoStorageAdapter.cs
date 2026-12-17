using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using NpOn.LocalQueryCatalog;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public interface IAccountInfoStorageAdapter
{
    Task<AccountInfoRModel?> AccountInfoActiveGetByAccountId(string accountId);
    Task<List<AccountInfoRModel>?> AccountInfoActiveGetByAccountIds(string[] accountIds);
    Task<List<AccountAddressRModel>?> AccountAddressesGetByIds(string[] accountIds);
    Task<List<AccountAddressRModel>?> AccountAddressesDefaultGetByAccountIds(string[] accountIds);
}

public sealed class AccountInfoStorageAdapter(
    IPostgresFactoryWrapper postgresFactoryWrapper,
    ILocalQueryCatalogClient catalogClient
) : IAccountInfoStorageAdapter
{
    public async Task<AccountInfoRModel?> AccountInfoActiveGetByAccountId(string accountId)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AccountServiceQueryCode.AccountInfoActiveGetByAccountId, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("account_id", accountId)).ConfigureAwait(false);
        return result.ToFirstOrDefault<AccountInfoRModel>();
    }

    public async Task<List<AccountInfoRModel>?> AccountInfoActiveGetByAccountIds(string[] accountIds)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AccountServiceQueryCode.AccountInfoActiveGetByAccountIds, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("account_ids", accountIds.AsArrayJoin())).ConfigureAwait(false);
        return result.ToList<AccountInfoRModel>();
    }

    public async Task<List<AccountAddressRModel>?> AccountAddressesGetByIds(string[] accountIds)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AccountServiceQueryCode.AccountAddressesGetByIds, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("ids", accountIds.AsArrayJoin())).ConfigureAwait(false);
        return result.ToList<AccountAddressRModel>();
    }

    public async Task<List<AccountAddressRModel>?> AccountAddressesDefaultGetByAccountIds(string[] accountIds)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AccountServiceQueryCode.AccountAddressesDefaultGetByAccountIds, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("account_ids", accountIds.AsArrayJoin())).ConfigureAwait(false);
        return result.ToList<AccountAddressRModel>();
    }
}
