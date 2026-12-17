using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

/// <summary>
/// Hosted lifecycle service for <c>NpOn.AccountService</c>.
/// Runs optional idempotent PostgreSQL schema bootstrap on startup when <c>App:IsStartAsync=true</c>.
/// </summary>
public sealed class HostingApp(
    ILogger<HostingApp> logger,
    IServiceScopeFactory scopeFactory) : IHostedService
{
    private const string SchemaScriptRelativePath = "SqlScripts/001_account_schema.sql";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("NpOn.AccountService HostingApp starting");

        string schemaPath = Path.Combine(AppContext.BaseDirectory, SchemaScriptRelativePath);
        if (!File.Exists(schemaPath))
        {
            return;
        }

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IPostgresFactoryWrapper? postgres = scope.ServiceProvider.GetService<IPostgresFactoryWrapper>();
        if (postgres == null)
        {
            return;
        }

        string ddl = await File.ReadAllTextAsync(schemaPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(ddl))
        {
            await postgres.Execute(new NpOnDbExecuteCommand
            {
                CommandText = ddl,
                ExecType = EExecType.Query
            }).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("NpOn.AccountService HostingApp stopping");
        return Task.CompletedTask;
    }
}
