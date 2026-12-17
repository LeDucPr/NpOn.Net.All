using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceReadModel.ReadModels;
using MicroServices.Tracker.Definitions.NpOn.TrackerEnum;
using NpOn.LocalQueryCatalog;

namespace MicroServices.Tracker.StorageAdapter.NpOn.TrackerStorageAdapter;

public interface ISystemLogStorageAdapter
{
    Task<List<SystemLogRModel>?> SearchBySeverityAsync(
        ETrackerSeverityBucket severityBucket,
        DateTime fromUtc,
        DateTime toUtc,
        string? serviceName = null,
        int limit = 100,
        int offset = 0,
        CancellationToken cancellationToken = default);

    Task<List<SystemLogRModel>?> SearchByTraceAsync(
        string traceId,
        CancellationToken cancellationToken = default);

    Task<List<SystemLogMinuteStatsRModel>?> GetStatsByMinuteAsync(
        DateTime fromUtc,
        DateTime toUtc,
        ETrackerSeverityBucket? severityBucket = null,
        string? serviceName = null,
        CancellationToken cancellationToken = default);
}

public sealed class SystemLogStorageAdapter(
    IClickHouseFactoryWrapper clickHouseFactoryWrapper,
    ILocalQueryCatalogClient queryCatalogClient
) : ISystemLogStorageAdapter
{
    private const int DefaultPageLimit = 100;
    private const int MaxPageLimit = 1_000;
    private const int UnfilteredSeverityBucketValue = 0;

    private readonly IClickHouseFactoryWrapper _clickHouseFactoryWrapper =
        clickHouseFactoryWrapper ?? throw new ArgumentNullException(nameof(clickHouseFactoryWrapper));
    private readonly ILocalQueryCatalogClient _queryCatalogClient =
        queryCatalogClient ?? throw new ArgumentNullException(nameof(queryCatalogClient));

    public async Task<List<SystemLogRModel>?> SearchBySeverityAsync(
        ETrackerSeverityBucket severityBucket,
        DateTime fromUtc,
        DateTime toUtc,
        string? serviceName = null,
        int limit = DefaultPageLimit,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        NpOnDbExecuteCommand command = await GetRequiredCommandAsync(
            ETrackerQueryCode.SystemLogSearchBySeverity,
            cancellationToken).ConfigureAwait(false);

        int safeLimit = limit <= 0 ? DefaultPageLimit : Math.Min(limit, MaxPageLimit);
        int safeOffset = offset < 0 ? 0 : offset;

        command
            .AddParameterValue("severity_bucket", (int)severityBucket)
            .AddParameterValue("from_utc", NormalizeUtc(fromUtc))
            .AddParameterValue("to_utc", NormalizeUtc(toUtc))
            .AddParameterValue("service_name", serviceName ?? string.Empty)
            .AddParameterValue("limit", safeLimit)
            .AddParameterValue("offset", safeOffset);

        var result = await _clickHouseFactoryWrapper.Execute(command).ConfigureAwait(false);
        return result.ToList<SystemLogRModel>();
    }

    public async Task<List<SystemLogRModel>?> SearchByTraceAsync(
        string traceId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return [];
        }

        NpOnDbExecuteCommand command = await GetRequiredCommandAsync(
            ETrackerQueryCode.SystemLogSearchByTrace,
            cancellationToken).ConfigureAwait(false);

        command.AddParameterValue("trace_id", traceId);

        var result = await _clickHouseFactoryWrapper.Execute(command).ConfigureAwait(false);
        return result.ToList<SystemLogRModel>();
    }

    public async Task<List<SystemLogMinuteStatsRModel>?> GetStatsByMinuteAsync(
        DateTime fromUtc,
        DateTime toUtc,
        ETrackerSeverityBucket? severityBucket = null,
        string? serviceName = null,
        CancellationToken cancellationToken = default)
    {
        NpOnDbExecuteCommand command = await GetRequiredCommandAsync(
            ETrackerQueryCode.SystemLogStatsByMinute,
            cancellationToken).ConfigureAwait(false);

        command
            .AddParameterValue("from_utc", NormalizeUtc(fromUtc))
            .AddParameterValue("to_utc", NormalizeUtc(toUtc))
            .AddParameterValue(
                "severity_bucket",
                severityBucket.HasValue ? (int)severityBucket.Value : UnfilteredSeverityBucketValue)
            .AddParameterValue("service_name", serviceName ?? string.Empty);

        var result = await _clickHouseFactoryWrapper.Execute(command).ConfigureAwait(false);
        return result.ToList<SystemLogMinuteStatsRModel>();
    }

    private async Task<NpOnDbExecuteCommand> GetRequiredCommandAsync(
        ETrackerQueryCode queryCode,
        CancellationToken cancellationToken)
    {
        string code = queryCode.ToQueryCode();
        NpOnDbExecuteCommand? command = await _queryCatalogClient
            .GetExecCommandAsync(code, EDb.ClickHouse, cancellationToken)
            .ConfigureAwait(false);

        return command ?? throw new InvalidOperationException(
            $"Local query catalog entry '{code}' for '{EDb.ClickHouse}' was not found.");
    }

    private static DateTime NormalizeUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
}
