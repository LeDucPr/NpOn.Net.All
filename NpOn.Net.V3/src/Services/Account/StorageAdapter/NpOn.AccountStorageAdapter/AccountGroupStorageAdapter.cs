using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using NpOn.LocalQueryCatalog;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public interface IAccountGroupStorageAdapter
{
    Task<List<AccountGroupRModel>?> AccountGroupGetByGroupIds(
        string[] groupIds,
        int pageSize,
        int pageIndex);
}

public sealed class AccountGroupStorageAdapter(
    IPostgresFactoryWrapper postgresFactoryWrapper,
    ILocalQueryCatalogClient catalogClient
) : IAccountGroupStorageAdapter
{
    public async Task<List<AccountGroupRModel>?> AccountGroupGetByGroupIds(
        string[] groupIds,
        int pageSize,
        int pageIndex)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AccountGroupServiceCode.AccountGroupGetByGroupIds, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("group_ids", groupIds.AsArrayJoin())
            .AddParameterValue("page_size", pageSize)
            .AddParameterValue("page_index", pageIndex)).ConfigureAwait(false);
        return result.ToList<AccountGroupRModel>();
    }
}
