using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;
using Common.Infrastructures.NpOn.KafkaExtCm.Events;
using Common.Infrastructures.NpOn.KafkaExtCm.Senders;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand.Commands;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceDomain.Domains;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceReadModel.ReadModels;
using MicroServices.Tracker.Definitions.NpOn.TrackerEnum;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using MicroServices.Tracker.Service.NpOn.TrackerService.Services;
using MicroServices.Tracker.StorageAdapter.NpOn.TrackerStorageAdapter;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.LocalQueryCatalog;
using NpOn.Observability.Tracker;
using NpOn.Observability.Tracker.Interceptors;
using NpOn.Observability.Tracker.Options;
using NpOn.Security.Jwt;

namespace NpOn.Integration.Tests;

public sealed class TrackerLogPipelineSimulationTests
{
    [Fact]
    public async Task Simulation01_FireAndForget_1000MixedLogs_ReturnsImmediatelyAndFlushesAsyncBatches()
    {
        var queue = new TrackerLogPartitionedQueue();
        var fakeClickHouse = new InMemoryClickHouseFactoryWrapper();
        var fakeKafka = new FakeKafkaProducer();
        var sink = new ClickHouseKafkaTrackerLogSink(
            NullLogger<ClickHouseKafkaTrackerLogSink>.Instance,
            fakeClickHouse,
            fakeKafka);

        using var writer = new TrackerLogBatchWriterService(
            queue,
            sink,
            NullLogger<TrackerLogBatchWriterService>.Instance);

        var trackerService = new TrackerLogService(queue, NullLogger<TrackerLogService>.Instance);

        const int errorCount = 200;
        const int warningCount = 300;
        const int normalCount = 500;
        const int totalCount = errorCount + warningCount + normalCount;

        var commands = new TrackerLogAddCommand[totalCount];
        int idx = 0;

        for (int i = 0; i < errorCount; i++)
        {
            commands[idx++] = CreateCommand(
                $"err-{i}",
                ETrackerLogLevel.Error,
                ETrackerSeverityBucket.Error,
                ETrackerLogCategory.GatewayHttpRequest,
                500,
                false,
                false);
        }

        for (int i = 0; i < warningCount; i++)
        {
            commands[idx++] = CreateCommand(
                $"warn-{i}",
                ETrackerLogLevel.Warning,
                ETrackerSeverityBucket.Warning,
                ETrackerLogCategory.DbQuery,
                429,
                false,
                true);
        }

        for (int i = 0; i < normalCount; i++)
        {
            commands[idx++] = CreateCommand(
                $"norm-{i}",
                ETrackerLogLevel.Information,
                ETrackerSeverityBucket.Normal,
                ETrackerLogCategory.GrpcOutbound,
                200,
                true,
                false);
        }

        await writer.StartAsync(CancellationToken.None);
        var resp = await trackerService.PushLogs(commands);
        Assert.True(resp.Status, resp.Message);
        Assert.Equal(totalCount, resp.TotalRow);

        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && fakeClickHouse.InsertedLogs.Count < totalCount)
        {
            await Task.Delay(25);
        }

        await writer.StopAsync(CancellationToken.None);

        Assert.Equal(totalCount, fakeClickHouse.InsertedLogs.Count);
        Assert.Equal(errorCount, fakeClickHouse.InsertedLogs.Count(x => x.SeverityBucket == ETrackerSeverityBucket.Error));
        Assert.Equal(warningCount, fakeClickHouse.InsertedLogs.Count(x => x.SeverityBucket == ETrackerSeverityBucket.Warning));
        Assert.Equal(normalCount, fakeClickHouse.InsertedLogs.Count(x => x.SeverityBucket == ETrackerSeverityBucket.Normal));
        Assert.True(fakeKafka.SentEvents.Count >= 3);
    }

    [Fact]
    public async Task Simulation02_ThreePartitionIsolation_NormalBurstShedsNormalOnly_ZeroErrorAndWarningDrops()
    {
        var queue = new TrackerLogPartitionedQueue();

        // Fill normal beyond capacity before draining -> Normal sheds oldest via DropOldest, Error/Warning stay intact
        int normalFloodCount = TrackerLogPartitionChannelOptions.NormalCap + 500;
        var flood = Enumerable.Range(0, normalFloodCount).Select(i => CreateCommand(
            $"flood-{i}",
            ETrackerLogLevel.Information,
            ETrackerSeverityBucket.Normal,
            ETrackerLogCategory.GatewayHttpRequest,
            200,
            true,
            false)).ToArray();

        int enqueuedFlood = queue.EnqueueBatch(flood);
        Assert.Equal(normalFloodCount, enqueuedFlood);
        Assert.True(queue.GetDepth(ETrackerSeverityBucket.Normal) <= TrackerLogPartitionChannelOptions.NormalCap);

        const int criticalErrorCount = 50;
        const int criticalWarnCount = 50;
        var critical = new List<TrackerLogAddCommand>(criticalErrorCount + criticalWarnCount);
        for (int i = 0; i < criticalErrorCount; i++)
        {
            critical.Add(CreateCommand($"crit-err-{i}", ETrackerLogLevel.Error, ETrackerSeverityBucket.Error, ETrackerLogCategory.GatewayHttpRequest, 500, false, false));
        }
        for (int i = 0; i < criticalWarnCount; i++)
        {
            critical.Add(CreateCommand($"crit-warn-{i}", ETrackerLogLevel.Warning, ETrackerSeverityBucket.Warning, ETrackerLogCategory.DbQuery, 429, false, true));
        }

        int enqueuedCrit = queue.EnqueueBatch(critical);
        Assert.Equal(criticalErrorCount + criticalWarnCount, enqueuedCrit);
        Assert.Equal(criticalErrorCount, queue.GetDepth(ETrackerSeverityBucket.Error));
        Assert.Equal(criticalWarnCount, queue.GetDepth(ETrackerSeverityBucket.Warning));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Simulation03_GatewayMiddleware_CapturesTraceLatencyErrorWarning_AndMasksSensitiveSecrets()
    {
        var publisher = new CapturingPublisher();
        var middleware = new TrackerGatewayLoggingMiddleware(
            async ctx =>
            {
                await Task.Delay(5);
                ctx.Response.StatusCode = 500;
            },
            publisher,
            NullLogger<TrackerGatewayLoggingMiddleware>.Instance,
            Options.Create(new TrackerPipelineOptions { ServiceName = "NpOn.SSO" }));

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = "POST";
        httpCtx.Request.Path = "/api/account/login";
        httpCtx.Request.ContentType = "application/json";
        byte[] body = Encoding.UTF8.GetBytes("{\"username\":\"alice\",\"password\":\"SuperSecret123!\",\"token\":\"Bearer xyz\"}");
        httpCtx.Request.Body = new MemoryStream(body);
        httpCtx.Request.ContentLength = body.Length;
        httpCtx.Connection.RemoteIpAddress = IPAddress.Parse("10.244.0.15");
        httpCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(SecurityClaimConstants.SubClaim, "01960000-0000-7000-8000-000000000077")
        ], "Bearer"));

        await middleware.InvokeAsync(httpCtx);

        Assert.Single(publisher.Published);
        TrackerTelemetryRecord rec = publisher.Published[0];
        Assert.Equal("NpOn.SSO", rec.ServiceName);
        Assert.Equal(500, rec.StatusCode);
        Assert.Equal(ETrackerPipelineSeverity.Error, rec.SeverityBucket);
        Assert.DoesNotContain("SuperSecret123!", rec.InputPayload ?? string.Empty, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(rec.TraceId));
    }

    [Fact]
    public async Task Simulation04_SystemLogStorageAdapter_ResolvesQueriesThroughLocalQueryCatalog()
    {
        string sourceDb = LiveTestEndpoints.FindTrackerCatalogDbPath();
        string tempDir = Path.Combine(Path.GetTempPath(), $"npon_v3_trk_sim_{Guid.CreateVersion7():N}");
        Directory.CreateDirectory(tempDir);
        string copiedDb = Path.Combine(tempDir, "tracker_queries.db");
        File.Copy(sourceDb, copiedDb);

        try
        {
            var catalog = new SqliteLocalQueryCatalogClient(
                Options.Create(new LocalQueryCatalogOptions
                {
                    CatalogDbPath = copiedDb,
                    ServiceName = "TrackerService",
                    AutoSeedIfMissing = false,
                    ReadOnlyAfterSeed = true
                }),
                [new ClickHouseLocalDbParamTypeResolver()],
                NullLogger<SqliteLocalQueryCatalogClient>.Instance);

            var fakeClickHouse = new InMemoryClickHouseFactoryWrapper();
            Guid logId = IndexerMode.CreateGuidV7();
            DateTime nowUtc = DateTime.UtcNow;

            fakeClickHouse.QueryResponder = cmd =>
            {
                if (cmd.CommandText.Contains("mv_system_log_1m_stats", StringComparison.Ordinal))
                {
                    return CreateFakeTabularResult(
                        new Dictionary<string, int>(StringComparer.Ordinal)
                        {
                            ["bucket_minute"] = 0,
                            ["severity_bucket"] = 1,
                            ["service_name"] = 2,
                            ["category"] = 3,
                            ["total_count"] = 4,
                            ["error_count"] = 5,
                            ["warning_count"] = 6,
                            ["total_duration_ms"] = 7
                        },
                        [[nowUtc, (int)ETrackerSeverityBucket.Error, "SSO", (int)ETrackerLogCategory.GatewayHttpRequest, 42L, 7L, 3L, 1250.5]]);
                }

                return CreateFakeTabularResult(
                    new Dictionary<string, int>(StringComparer.Ordinal)
                    {
                        ["id"] = 0, ["event_date"] = 1, ["level"] = 2, ["source"] = 3, ["message"] = 4,
                        ["log_type"] = 5, ["created_at"] = 6, ["trace_id"] = 7, ["correlation_id"] = 8,
                        ["service_name"] = 9, ["action_name"] = 10, ["category"] = 11, ["severity_bucket"] = 12,
                        ["is_success"] = 13, ["has_warning"] = 14, ["status_code"] = 15, ["duration_ms"] = 16,
                        ["query_code"] = 17, ["error_code"] = 18, ["error_message"] = 19, ["input_payload"] = 20,
                        ["output_summary"] = 21, ["client_ip"] = 22, ["account_id"] = 23
                    },
                    [[
                        logId, nowUtc, (byte)ETrackerLogLevel.Error, "TrackerGatewayLoggingMiddleware",
                        "Simulated ClickHouse query row", (byte)ETrackerLogType.ErrorLog, nowUtc,
                        "trace-lookup-001", "corr-lookup-001", "SSO", "POST /api/login",
                        (int)ETrackerLogCategory.GatewayHttpRequest, (int)ETrackerSeverityBucket.Error,
                        false, false, 500, 48.25, "q_login", "HTTP_500", "Boom",
                        "{\"password\":\"***\"}", "Status=500", "127.0.0.1", "acc-42"
                    ]]);
            };

            var adapter = new SystemLogStorageAdapter(fakeClickHouse, catalog);
            var bySeverity = await adapter.SearchBySeverityAsync(ETrackerSeverityBucket.Error, nowUtc.AddMinutes(-15), nowUtc.AddMinutes(5), "SSO", 50, 0);
            var byTrace = await adapter.SearchByTraceAsync("trace-lookup-001");
            var stats = await adapter.GetStatsByMinuteAsync(nowUtc.AddMinutes(-15), nowUtc.AddMinutes(5), ETrackerSeverityBucket.Error, "SSO");

            Assert.Equal(3, fakeClickHouse.ExecutedCommands.Count);
            Assert.NotNull(bySeverity);
            Assert.Single(bySeverity!);
            Assert.Equal(logId, bySeverity[0].Id);
            Assert.NotNull(byTrace);
            Assert.Single(byTrace!);
            Assert.Equal("SSO", byTrace[0].ServiceName);
            Assert.NotNull(stats);
            Assert.Single(stats!);
            Assert.Equal(42L, stats[0].TotalCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Simulation05_PrometheusMetrics_ExposesPerPartitionCountersAndQueueDepth()
    {
        var queue = new TrackerLogPartitionedQueue();
        queue.TryEnqueue(new SystemLog
        {
            Level = ETrackerLogLevel.Error,
            SeverityBucket = ETrackerSeverityBucket.Error,
            Category = ETrackerLogCategory.GatewayHttpRequest,
            Message = "prom-error"
        });

        TrackerLogMetrics.TrackBatchFlush(ETrackerSeverityBucket.Error, 12.345, 1, succeeded: true);
        string metricsText = TrackerLogMetrics.Collect(queue);
        Assert.Contains("# HELP npon_tracker_logs_ingested_total", metricsText);
        Assert.Contains("# TYPE npon_tracker_logs_persisted_total counter", metricsText);
    }

    [Fact]
    public void Simulation06_Bug5Regression_TrackerGrpcLogBatchShipper_SingleProcessUid_AndErrorCodePreserved()
    {
        Guid procId = IndexerMode.CreateGuidV7();
        var record = new TrackerTelemetryRecord
        {
            Source = "TestSource",
            Message = "TestMessage",
            ProcessUid = procId.ToString("D"),
            ErrorCode = "CONFLICT_409",
            Attributes = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer secret-jwt",
                ["safe_key"] = "safe_val"
            }
        };

        TrackerLogAddCommand cmd = TrackerGrpcLogBatchShipper.ToCommand(record);
        Assert.Equal(procId, cmd.ProcessUId);
        Assert.Equal("CONFLICT_409", cmd.TelemetryErrorCode);
        Assert.Equal(TrackerPipelineConstants.MaskedValue, cmd.Attributes["Authorization"]);
        Assert.Equal("safe_val", cmd.Attributes["safe_key"]);
    }

    private static TrackerLogAddCommand CreateCommand(
        string message,
        ETrackerLogLevel level,
        ETrackerSeverityBucket bucket,
        ETrackerLogCategory category,
        int statusCode,
        bool isSuccess,
        bool hasWarning) => new()
    {
        Message = message,
        Source = "IntegrationSim",
        Level = level,
        SeverityBucket = bucket,
        Category = category,
        StatusCode = statusCode,
        IsSuccess = isSuccess,
        HasWarning = hasWarning,
        ServiceName = "NpOn.SSO",
        ActionName = "SimAction",
        TraceId = Guid.NewGuid().ToString("N"),
        CorrelationId = Guid.NewGuid().ToString("N"),
        EventDate = DateTime.UtcNow
    };

    private sealed class CapturingPublisher : ITrackerLogPublisher
    {
        public List<TrackerTelemetryRecord> Published { get; } = [];
        public bool TryPublish(TrackerTelemetryRecord record)
        {
            Published.Add(record);
            return true;
        }
        public long GetDroppedCount(ETrackerPipelineSeverity severity) => 0;
    }

    private sealed class FakeKafkaProducer : IKafkaProducer
    {
        public ConcurrentBag<IKafkaEvent> SentEvents { get; } = [];
        public void AddEvent(IKafkaEvent @event, bool isCompress = false) => SentEvents.Add(@event);
    }

    private sealed class FakeClickHouseTabularResult(
        IReadOnlyDictionary<string, int> nameToIndexMap,
        IReadOnlyList<object[]> rawData) : NpOnWrapperResult, INpOnSuperTableWrapper
    {
        public IReadOnlyDictionary<int, INpOnRowWrapper?> RowWrappers { get; } = new Dictionary<int, INpOnRowWrapper?>();
        public INpOnCollectionWrapper CollectionWrappers => throw new NotImplementedException();
        public IReadOnlyDictionary<string, int>? NameToIndexMap { get; } = nameToIndexMap;
        public IReadOnlyList<object[]>? RawData { get; } = rawData;
    }

    private static FakeClickHouseTabularResult CreateFakeTabularResult(Dictionary<string, int> nameToIdx, List<object[]> rows)
    {
        var res = new FakeClickHouseTabularResult(nameToIdx, rows);
        res.SetSuccess();
        return res;
    }
}
