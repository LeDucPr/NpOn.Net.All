using System.Text;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

/// <summary>
/// Tracks startup PostgreSQL schema bootstrap state for <c>/healthz/ready</c>.
/// </summary>
public sealed class AccountSchemaBootstrapState
{
    private volatile bool _isBootstrapEnabled;
    private volatile bool _isCompleted;
    private volatile string? _lastError;

    public bool IsBootstrapEnabled => _isBootstrapEnabled;
    public bool IsReady => !_isBootstrapEnabled || _isCompleted;
    public string? LastError => _lastError;

    internal void MarkRequired()
    {
        _isBootstrapEnabled = true;
        _isCompleted = false;
        _lastError = null;
    }

    internal void MarkSucceeded()
    {
        _isCompleted = true;
        _lastError = null;
    }

    internal void MarkFailed(string error)
    {
        _isCompleted = false;
        _lastError = error;
    }
}

/// <summary>
/// Hosted lifecycle service for <c>NpOn.AccountService</c>.
/// Runs idempotent PostgreSQL schema (<c>001_account_schema.sql</c>) and Saga migration
/// (<c>V001__saga_core.sql</c>) under a single transaction-scoped advisory lock
/// (<c>pg_advisory_xact_lock(7031001001)</c>) when <c>App:IsStartAsync=true</c>.
/// </summary>
public sealed class HostingApp(
    ILogger<HostingApp> logger,
    IServiceScopeFactory scopeFactory,
    AccountSchemaBootstrapState? bootstrapState = null) : IHostedService
{
    private const long AdvisoryLockKey = 7_031_001_001L;
    private const string SchemaScriptRelativePath = "SqlScripts/001_account_schema.sql";
    private const string SagaMigrationRelativePath = "Migrations/V001__saga_core.sql";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("NpOn.AccountService HostingApp starting");

        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IPostgresFactoryWrapper? postgres = scope.ServiceProvider.GetService<IPostgresFactoryWrapper>();
        if (postgres == null)
        {
            bootstrapState?.MarkSucceeded();
            return;
        }

        bootstrapState?.MarkRequired();

        string schemaPath = Path.Combine(AppContext.BaseDirectory, SchemaScriptRelativePath);
        string sagaPath = Path.Combine(AppContext.BaseDirectory, SagaMigrationRelativePath);

        var ddlBuilder = new StringBuilder();
        ddlBuilder.AppendLine("BEGIN;");
        ddlBuilder.Append("SELECT pg_advisory_xact_lock(").Append(AdvisoryLockKey).AppendLine(");");

        bool hasScripts = false;
        if (File.Exists(schemaPath))
        {
            string accountDdl = await File.ReadAllTextAsync(schemaPath, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(accountDdl))
            {
                ddlBuilder.AppendLine(accountDdl);
                hasScripts = true;
            }
        }
        else
        {
            logger.LogWarning("Account schema SQL script not found at '{Path}'.", schemaPath);
        }

        string? sagaDdl = File.Exists(sagaPath)
            ? await File.ReadAllTextAsync(sagaPath, cancellationToken).ConfigureAwait(false)
            : PostgresSagaMigrations.ReadCoreMigrationSql(AppContext.BaseDirectory);

        if (!string.IsNullOrWhiteSpace(sagaDdl))
        {
            ddlBuilder.AppendLine(sagaDdl);
            hasScripts = true;
        }
        else
        {
            logger.LogWarning("Saga core migration SQL script not found at '{Path}' or embedded resources.", sagaPath);
        }

        ddlBuilder.AppendLine("COMMIT;");

        if (!hasScripts)
        {
            bootstrapState?.MarkSucceeded();
            return;
        }

        INpOnWrapperResult? result = await postgres.Execute(new NpOnDbExecuteCommand
        {
            CommandText = ddlBuilder.ToString(),
            ExecType = EExecType.Query
        }).ConfigureAwait(false);

        if (result is not { Status: true })
        {
            string error = result?.ErrorMessage ?? result?.LastException?.Message ?? "Unknown PostgreSQL DDL error";
            bootstrapState?.MarkFailed(error);
            logger.LogError(
                result?.LastException,
                "Critical AccountService PostgreSQL schema/saga DDL bootstrap failed under advisory lock {LockKey}: {Error}",
                AdvisoryLockKey,
                error);
            throw new InvalidOperationException($"AccountService schema bootstrap failed: {error}", result?.LastException);
        }

        bootstrapState?.MarkSucceeded();
        logger.LogInformation("AccountService PostgreSQL schema and V001__saga_core.sql bootstrapped idempotently.");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("NpOn.AccountService HostingApp stopping");
        return Task.CompletedTask;
    }
}
