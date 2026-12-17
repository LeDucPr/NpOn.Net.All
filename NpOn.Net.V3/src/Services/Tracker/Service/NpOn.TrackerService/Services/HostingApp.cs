using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;

namespace MicroServices.Tracker.Service.NpOn.TrackerService.Services;

/// <summary>
/// Hosted lifecycle service for <c>NpOn.TrackerService</c> that executes idempotent ClickHouse DDL
/// from <c>SqlScripts/001_tracker_clickhouse_schema.sql</c> when enabled.
/// </summary>
public sealed class HostingApp(
    ILogger<HostingApp> logger,
    IClickHouseFactoryWrapper? clickHouseFactoryWrapper = null
) : IHostedService
{
    private const string SchemaScriptRelativePath = "SqlScripts/001_tracker_clickhouse_schema.sql";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("NpOn.TrackerService HostingApp starting");

        if (clickHouseFactoryWrapper == null)
        {
            logger.LogInformation("ClickHouse is disabled or IClickHouseFactoryWrapper is not registered; skipping DDL init.");
            return;
        }

        string sqlFilePath = Path.Combine(AppContext.BaseDirectory, SchemaScriptRelativePath);
        if (!File.Exists(sqlFilePath))
        {
            logger.LogWarning("ClickHouse schema SQL script not found at path: {Path}", sqlFilePath);
            return;
        }

        string sqlContent = await File.ReadAllTextAsync(sqlFilePath, cancellationToken).ConfigureAwait(false);
        string[] commands = sqlContent.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string commandText in commands)
        {
            if (string.IsNullOrWhiteSpace(commandText))
                continue;

            var result = await clickHouseFactoryWrapper.Execute(new NpOnDbExecuteCommand
            {
                CommandText = commandText,
                ExecType = EExecType.Query
            }).ConfigureAwait(false);

            if (result?.Status != true)
            {
                logger.LogError("Failed to execute ClickHouse DDL statement: {CommandText}", commandText);
                throw new InvalidOperationException("Critical ClickHouse table initialization failure.");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("NpOn.TrackerService HostingApp stopping");
        return Task.CompletedTask;
    }
}
