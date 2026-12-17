using System.Collections.Concurrent;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceDomain.Domains;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using NpOn.Grpc.Contracts;
using NpOn.Security.Jwt.Services;

namespace NpOn.Integration.Tests.Infrastructure;

public sealed class TestHostEnvironment(string environmentName = "Development") : IHostEnvironment
{
    public string EnvironmentName { get; set; } = environmentName;
    public string ApplicationName { get; set; } = "NpOn.Integration.Tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

public sealed class EmptyHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}

public sealed class EmptyJwksProvider : IJwksKeyProvider
{
    public ValueTask<IReadOnlyCollection<SecurityKey>> GetSigningKeysAsync(string? kid = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyCollection<SecurityKey>>([]);
    public IReadOnlyCollection<SecurityKey> GetSigningKeys(string? kid = null) => [];
    public void UpdateKeys(IEnumerable<SecurityKey> keys) { }
}

public sealed class StubPermissionInternalService : IAccountPermissionInternalService
{
    public Task<CommonResponse<AccountPermissionExceptionRModel[]?>> AccountPermissionExceptionQuickGetByAccountId(
        AccountPermissionExceptionGetByAccountIdQuery exceptionGetByAccountIdQuery) =>
        Task.FromResult(new CommonResponse<AccountPermissionExceptionRModel[]?> { Status = true, Data = [] });

    public Task<CommonResponse<bool>> SyncPermissionWithController(AccountPermissionControllerAddOrChangeCommand[] command) =>
        Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

    public Task<CommonResponse<bool>> ClearOldControllersVersion(AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand command) =>
        Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

    public Task<CommonResponse<bool>> AddOrChangeAccountPermissionException(AccountPermissionExceptionAddOrChangeCommand[] commands) =>
        Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

    public Task<CommonResponse<bool>> AddOrChangeManyAccountPermissionException(AccountPermissionExceptionAddOrChangeManyCommand command) =>
        Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

    public Task<CommonResponse<AccountPermissionExceptionCacheState?>> HealAndRefreshPermissionState(string accountId) =>
        Task.FromResult(new CommonResponse<AccountPermissionExceptionCacheState?>
        {
            Status = true,
            Data = new AccountPermissionExceptionCacheState { CatalogVersion = 1, BasePermissionMask = 1, IsAccountActive = true }
        });

    public Task<CommonResponse<AccountPermissionControllerRModel?>> GetPermissionControllerByCode(string controllerCode) =>
        Task.FromResult(new CommonResponse<AccountPermissionControllerRModel?> { Status = true, Data = null });

    public Task<CommonResponse<bool>> ChangeAccountBasePermissionAsync(
        Guid accountId,
        MicroServices.Account.Definitions.NpOn.AccountEnum.EPermission newPermission,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });
}

public sealed class InMemoryPostgresFactoryWrapper(bool returnNull = false) : IPostgresFactoryWrapper
{
    public List<BaseDomain> AddedDomains { get; } = [];
    public List<BaseDomain> UpdatedDomains { get; } = [];
    public List<BaseDomain> MergedDomains { get; } = [];

    public string? FactoryOptionCode => "in-memory-pg";
    public EDb GetDbType() => EDb.Postgres;

    private INpOnWrapperResult? MaybeOk()
    {
        if (returnNull) return null;
        var r = new NpOnWrapperResult();
        r.SetSuccess();
        return r;
    }

    public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand) => Task.FromResult(MaybeOk());
    public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Task.FromResult(MaybeOk());
    public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Task.FromResult(MaybeOk());
    public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Task.FromResult(new List<T>());
    public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Task.FromResult(new List<T>());
    public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Task.FromResult(MaybeOk());
    public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) =>
        Task.FromResult(returnNull ? null : new Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>());

    public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain =>
        new NpOnDbCommand(EDb.Postgres, "-- in-memory");

    public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain
    {
        AddedDomains.AddRange(domains);
        return Task.FromResult(MaybeOk());
    }

    public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain
    {
        UpdatedDomains.AddRange(domains);
        return Task.FromResult(MaybeOk());
    }

    public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain
    {
        MergedDomains.AddRange(domains);
        return Task.FromResult(MaybeOk());
    }

    public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Task.FromResult(MaybeOk());
    public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Task.FromResult(MaybeOk());
    public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult(MaybeOk());
    public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult(MaybeOk());
}

public sealed class InMemoryClickHouseFactoryWrapper : IClickHouseFactoryWrapper
{
    public ConcurrentQueue<SystemLog> InsertedLogs { get; } = new();
    public ConcurrentQueue<NpOnDbExecuteCommand> ExecutedCommands { get; } = new();
    public Func<NpOnDbExecuteCommand, INpOnWrapperResult?>? QueryResponder { get; set; }

    public string? FactoryOptionCode => "in-memory-ch";
    public EDb GetDbType() => EDb.ClickHouse;

    private static NpOnWrapperResult Ok()
    {
        var ok = new NpOnWrapperResult();
        ok.SetSuccess();
        return ok;
    }

    public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand)
    {
        ExecutedCommands.Enqueue(npOnExecuteCommand);
        INpOnWrapperResult? resp = QueryResponder?.Invoke(npOnExecuteCommand);
        return Task.FromResult<INpOnWrapperResult?>(resp ?? Ok());
    }

    public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Task.FromResult<INpOnWrapperResult?>(Ok());
    public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
    public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Task.FromResult(new List<T>());
    public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Task.FromResult(new List<T>());
    public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
    public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) =>
        Task.FromResult<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?>(new());

    public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain =>
        new NpOnDbCommand(EDb.ClickHouse, "-- in-memory-ch");

    public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain
    {
        foreach (T item in domains)
        {
            if (item is SystemLog log)
                InsertedLogs.Enqueue(log);
        }
        return Task.FromResult<INpOnWrapperResult?>(Ok());
    }

    public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Add(domains, isUseDefaultWhenNull);
    public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Add(domains, isUseDefaultWhenNull);
    public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
    public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Task.FromResult<INpOnWrapperResult?>(Ok());
    public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Add(domains, isUseDefaultWhenNull);
    public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Add(domains, isUseDefaultWhenNull);
}

public sealed class StubSagaPostgresMergeStrategy : ISagaPostgresMergeStrategy
{
    public bool CanHandle(IBulkCapableFactoryWrapper repository) => true;

    public Task<SagaCommitResult> CommitAsync(
        SagaTransactionExecutionPlan plan,
        CancellationToken cancellationToken = default)
    {
        if (plan.Repository is InMemoryPostgresFactoryWrapper pg)
        {
            foreach (SagaDomainBatchOp op in plan.DomainOps)
            {
                if (op.Action == ERepositoryAction.Add) pg.AddedDomains.AddRange(op.Domains);
                else if (op.Action == ERepositoryAction.Update) pg.UpdatedDomains.AddRange(op.Domains);
                else if (op.Action == ERepositoryAction.Merge) pg.MergedDomains.AddRange(op.Domains);
            }
        }

        return Task.FromResult(new SagaCommitResult
        {
            Succeeded = true,
            OutboxInsertedCount = plan.ExplicitOutboxEvents.Count
        });
    }
}
