using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using NpOn.LocalQueryCatalog;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

public interface IAuthenticationStorageAdapter
{
    Task<List<AccountRModel>?> AccountGetByNumberPhoneOrEmailOrUsername(
        string phoneNumber,
        string email,
        string username);

    Task<AccountRModel?> AccountGetByUsernameAndPassword(string username, string password);

    Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string refreshToken);

    Task<AccountRModel?> AccountGetById(string accountId);

    Task<List<AccountRModel>?> AccountGetByIds(string[]? accountIds);

    Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sessionId);

    Task<List<AccountRModel>?> AccountGetDisabledIds();

    string GetEmbeddedSchemaSql();
}

public sealed class AuthenticationStorageAdapter(
    IPostgresFactoryWrapper postgresFactoryWrapper,
    ILocalQueryCatalogClient catalogClient
) : IAuthenticationStorageAdapter
{
    public async Task<List<AccountRModel>?> AccountGetByNumberPhoneOrEmailOrUsername(
        string phoneNumber,
        string email,
        string username)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AuthenServiceQueryCode.AccountGetByUsernameOrPhoneNumberOrEmail, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("phone_number", phoneNumber)
            .AddParameterValue("email", email)
            .AddParameterValue("username", username)).ConfigureAwait(false);
        return result.ToList<AccountRModel>();
    }

    public async Task<AccountRModel?> AccountGetByUsernameAndPassword(string username, string password)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AuthenServiceQueryCode.AccountGetByUsernameAndPassword, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("username", username)
            .AddParameterValue("password", password)).ConfigureAwait(false);
        return result.ToFirstOrDefault<AccountRModel>();
    }

    public async Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string refreshToken)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AuthenServiceQueryCode.AccountLoginInfoGetByRefreshToken, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("refresh_token", refreshToken)).ConfigureAwait(false);
        return result.ToList<AccountLoginRModel>();
    }

    public async Task<AccountRModel?> AccountGetById(string accountId)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AuthenServiceQueryCode.AccountGetById, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("id", accountId)).ConfigureAwait(false);
        return result.ToFirstOrDefault<AccountRModel>();
    }

    public async Task<List<AccountRModel>?> AccountGetByIds(string[]? accountIds)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AuthenServiceQueryCode.AccountGetByIds, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("ids", accountIds.AsArrayJoin())).ConfigureAwait(false);
        return result.ToList<AccountRModel>();
    }

    public async Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sessionId)
    {
        var command = await catalogClient
            .GetExecCommandAsync(AuthenServiceQueryCode.AccountLoginInfoGetBySessionId, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command
            .AddParameterValue("session_id", sessionId)).ConfigureAwait(false);
        return result.ToFirstOrDefault<AccountLoginRModel>();
    }

    public async Task<List<AccountRModel>?> AccountGetDisabledIds()
    {
        var command = await catalogClient
            .GetExecCommandAsync(AuthenServiceQueryCode.AccountGetDisabledIds, EDb.Postgres)
            .ConfigureAwait(false);
        if (command == null)
            return null;

        var result = await postgresFactoryWrapper.Execute(command).ConfigureAwait(false);
        if (result is not { Status: true })
            return null;

        return result.ToList<AccountRModel>() ?? [];
    }

    public string GetEmbeddedSchemaSql()
    {
        using Stream? stream = typeof(AuthenticationStorageAdapter).Assembly
            .GetManifestResourceStream(
                "MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter.SqlScripts.001_account_schema.sql");
        if (stream is null)
            return string.Empty;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
