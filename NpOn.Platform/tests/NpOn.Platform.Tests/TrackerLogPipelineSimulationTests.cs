using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Observability.Tracker;
using NpOn.Observability.Tracker.Interceptors;
using NpOn.Observability.Tracker.Metrics;
using NpOn.Observability.Tracker.Options;
using NpOn.Observability.Tracker.Wal;

namespace NpOn.Platform.Tests;

public class TrackerLogPipelineSimulationTests
{
    [Fact]
    public async Task Simulation01_BackgroundFlusher_ShipsBatches_TripsCircuitBreaker_SpoolsWal_AndReplays()
    {
        string tempWalDir = Path.Combine(Path.GetTempPath(), $"npon-flusher-sim-{Guid.NewGuid():N}");
        try
        {
            var options = new TrackerPipelineOptions
            {
                Enabled = true,
                ServiceName = "SSO",
                EnableWalFallback = true,
                WalDirectory = tempWalDir,
                CircuitBreakerFailureThreshold = 2,
                CircuitBreakerOpenSeconds = 60
            };

            var shipper = new ToggleShipper { ShouldSucceed = true };
            var services = new ServiceCollection();
            services.AddScoped<ITrackerLogBatchShipper>(_ => shipper);
            using ServiceProvider sp = services.BuildServiceProvider();

            var metrics = new TrackerClientMetrics(options);
            var publisher = new TrackerLogChannelPublisher(100, 100, 100, metrics);
            var walSink = new NdjsonWalFallbackSink(options, NullLogger<NdjsonWalFallbackSink>.Instance);

            using var flusher = new TrackerLogBackgroundFlusher(
                publisher,
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<TrackerLogBackgroundFlusher>.Instance,
                Options.Create(options),
                walSink,
                metrics);

            // 1. Start flusher: primary shipping succeeds
            await flusher.StartAsync(CancellationToken.None);
            try
            {
                Assert.True(publisher.TryPublish(new TrackerTelemetryRecord
                {
                    TraceId = "trace-ok-1",
                    SeverityBucket = ETrackerPipelineSeverity.Error,
                    Level = ETrackerPipelineLogLevel.Error,
                    Message = "primary ok"
                }));

                bool shippedFirst = await WaitUntilAsync(() => shipper.Shipped.Count >= 1, TimeSpan.FromSeconds(5));
                Assert.True(shippedFirst, "Expected primary shipper to flush initial Error batch.");

                // 2. Simulate outage -> flusher fails primary RPC, trips circuit breaker, and spools to WAL
                shipper.ShouldSucceed = false;
                Assert.True(publisher.TryPublish(new TrackerTelemetryRecord
                {
                    TraceId = "trace-outage-1",
                    SeverityBucket = ETrackerPipelineSeverity.Error,
                    Level = ETrackerPipelineLogLevel.Error,
                    Message = "outage 1"
                }));
                Assert.True(publisher.TryPublish(new TrackerTelemetryRecord
                {
                    TraceId = "trace-outage-2",
                    SeverityBucket = ETrackerPipelineSeverity.Error,
                    Level = ETrackerPipelineLogLevel.Error,
                    Message = "outage 2"
                }));

                bool spooledToWal = await WaitUntilAsync(
                    () => Directory.Exists(tempWalDir) && Directory.GetFiles(tempWalDir, "wal_*.ndjson").Length >= 1,
                    TimeSpan.FromSeconds(5));
                Assert.True(spooledToWal, "Expected flusher to spool failed Error records to NDJSON WAL.");
            }
            finally
            {
                await flusher.StopAsync(CancellationToken.None);
            }

            // 3. Recovery -> WAL replays spooled outage records with zero loss
            shipper.ShouldSucceed = true;
            int replayed = await walSink.ReplayPendingAsync(
                (_, b, ct) => shipper.ShipBatchAsync(b, ct),
                maxFilesPerCycle: 10);

            Assert.True(replayed >= 2, $"Expected at least 2 replayed outage records, got {replayed}");
            var shippedTraceIds = shipper.Shipped.Select(r => r.TraceId).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("trace-ok-1", shippedTraceIds);
            Assert.Contains("trace-outage-1", shippedTraceIds);
            Assert.Contains("trace-outage-2", shippedTraceIds);
        }
        finally
        {
            if (Directory.Exists(tempWalDir))
                Directory.Delete(tempWalDir, recursive: true);
        }
    }

    [Fact]
    public void Simulation02_ThreePartitionIsolation_NormalBurstShedsNormalOnly_ZeroErrorAndWarningDrops()
    {
        var publisher = new TrackerLogChannelPublisher(errorCapacity: 50, warningCapacity: 50, normalCapacity: 10);
        for (int i = 0; i < 25; i++)
        {
            publisher.TryPublish(new TrackerTelemetryRecord
            {
                SeverityBucket = ETrackerPipelineSeverity.Normal,
                TraceId = $"c-norm-{i}"
            });
        }
        for (int i = 0; i < 25; i++)
        {
            Assert.True(publisher.TryPublish(new TrackerTelemetryRecord
            {
                SeverityBucket = ETrackerPipelineSeverity.Error,
                TraceId = $"c-err-{i}"
            }));
            Assert.True(publisher.TryPublish(new TrackerTelemetryRecord
            {
                SeverityBucket = ETrackerPipelineSeverity.Warning,
                TraceId = $"c-warn-{i}"
            }));
        }

        Assert.Equal(15, publisher.GetDroppedCount(ETrackerPipelineSeverity.Normal));
        Assert.Equal(0, publisher.GetDroppedCount(ETrackerPipelineSeverity.Error));
        Assert.Equal(0, publisher.GetDroppedCount(ETrackerPipelineSeverity.Warning));
        Assert.Equal(25, publisher.GetQueueDepth(ETrackerPipelineSeverity.Error));
        Assert.Equal(25, publisher.GetQueueDepth(ETrackerPipelineSeverity.Warning));
    }

    [Fact]
    public async Task Simulation03_GatewayMiddleware_CapturesTraceLatencyErrorWarning_AndMasksSensitiveSecrets()
    {
        var spyPublisher = new SpyTrackerLogPublisher();
        var options = Options.Create(new TrackerPipelineOptions
        {
            Enabled = true,
            CapturePayload = true,
            ServiceName = "SSO",
            SlowRequestWarningThresholdMs = 5_000.0
        });

        var okMiddleware = new TrackerGatewayLoggingMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "application/json";
                return Task.CompletedTask;
            },
            spyPublisher,
            NullLogger<TrackerGatewayLoggingMiddleware>.Instance,
            options);

        var okContext = CreateHttpContext(
            HttpMethods.Get,
            "/api/orders",
            queryString: "?page=2&token=super-secret-jwt-value",
            traceId: "trace-ok-001",
            accountId: "acc-100");
        await okMiddleware.InvokeAsync(okContext);

        var warnMiddleware = new TrackerGatewayLoggingMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.ContentType = "application/json";
                return Task.CompletedTask;
            },
            spyPublisher,
            NullLogger<TrackerGatewayLoggingMiddleware>.Instance,
            options);

        var warnContext = CreateHttpContext(
            HttpMethods.Post,
            "/api/auth/login",
            jsonBody: "{\"username\":\"alice\",\"password\":\"MySecretPass123!\",\"api_key\":\"ak-live-secret\",\"nested\":{\"refreshToken\":\"rt-secret-999\"}}",
            traceId: "trace-warn-002",
            accountId: "acc-200");
        await warnMiddleware.InvokeAsync(warnContext);

        var errMiddleware = new TrackerGatewayLoggingMiddleware(
            _ => throw new InvalidOperationException("Downstream database timeout"),
            spyPublisher,
            NullLogger<TrackerGatewayLoggingMiddleware>.Instance,
            options);

        var errContext = CreateHttpContext(
            HttpMethods.Post,
            "/api/payment/charge",
            jsonBody: "{\"orderId\":\"ord-42\",\"pwd\":\"HiddenPwd999\",\"authorization\":\"Bearer top-secret-bearer\"}",
            traceId: "trace-err-003",
            accountId: "acc-300");

        await Assert.ThrowsAsync<InvalidOperationException>(() => errMiddleware.InvokeAsync(errContext));

        Assert.Equal(3, spyPublisher.Records.Count);

        var okRec = spyPublisher.Records[0];
        Assert.Equal(ETrackerPipelineSeverity.Normal, okRec.SeverityBucket);
        Assert.Equal(ETrackerPipelineLogLevel.Information, okRec.Level);
        Assert.True(okRec.IsSuccess);
        Assert.False(okRec.HasWarning);
        Assert.Equal(200, okRec.StatusCode);
        Assert.Equal("trace-ok-001", okRec.TraceId);
        Assert.True(okRec.DurationMs >= 0);
        Assert.Equal("acc-100", okRec.AccountId);
        Assert.Contains("page=2", okRec.InputPayload);
        Assert.Contains($"token={TrackerPipelineConstants.MaskedValue}", okRec.InputPayload);
        Assert.DoesNotContain("super-secret-jwt-value", okRec.InputPayload);

        var warnRec = spyPublisher.Records[1];
        Assert.Equal(ETrackerPipelineSeverity.Warning, warnRec.SeverityBucket);
        Assert.Equal(ETrackerPipelineLogLevel.Warning, warnRec.Level);
        Assert.False(warnRec.IsSuccess);
        Assert.True(warnRec.HasWarning);
        Assert.Equal(401, warnRec.StatusCode);
        Assert.Equal("HTTP_401", warnRec.ErrorCode);
        Assert.Equal("trace-warn-002", warnRec.TraceId);
        Assert.Contains("\"username\":\"alice\"", warnRec.InputPayload);
        Assert.Contains($"\"password\":\"{TrackerPipelineConstants.MaskedValue}\"", warnRec.InputPayload);
        Assert.Contains($"\"api_key\":\"{TrackerPipelineConstants.MaskedValue}\"", warnRec.InputPayload);
        Assert.Contains($"\"refreshToken\":\"{TrackerPipelineConstants.MaskedValue}\"", warnRec.InputPayload);
        Assert.DoesNotContain("MySecretPass123!", warnRec.InputPayload);
        Assert.DoesNotContain("ak-live-secret", warnRec.InputPayload);
        Assert.DoesNotContain("rt-secret-999", warnRec.InputPayload);

        var errRec = spyPublisher.Records[2];
        Assert.Equal(ETrackerPipelineSeverity.Error, errRec.SeverityBucket);
        Assert.Equal(ETrackerPipelineLogLevel.Error, errRec.Level);
        Assert.False(errRec.IsSuccess);
        Assert.False(errRec.HasWarning);
        Assert.Equal(500, errRec.StatusCode);
        Assert.Equal(nameof(InvalidOperationException), errRec.ErrorCode);
        Assert.Contains("Downstream database timeout", errRec.ErrorMessage);
        Assert.Equal("trace-err-003", errRec.TraceId);
        Assert.Contains("\"orderId\":\"ord-42\"", errRec.InputPayload);
        Assert.Contains($"\"pwd\":\"{TrackerPipelineConstants.MaskedValue}\"", errRec.InputPayload);
        Assert.Contains($"\"authorization\":\"{TrackerPipelineConstants.MaskedValue}\"", errRec.InputPayload);
        Assert.DoesNotContain("HiddenPwd999", errRec.InputPayload);
        Assert.DoesNotContain("top-secret-bearer", errRec.InputPayload);
    }

    [Fact]
    public async Task Simulation06_OutboundAndInboundGrpc_PropagatesSpanHierarchyTargetEndpointAndSelfExcludesTracker()
    {
        var ssoSpy = new SpyTrackerLogPublisher();
        var accountSpy = new SpyTrackerLogPublisher();

        var ssoInterceptor = new TrackerGrpcLoggingInterceptor(
                ssoSpy,
                NullLogger<TrackerGrpcLoggingInterceptor>.Instance,
                options: Options.Create(new TrackerPipelineOptions { ServiceName = "SSO", Enabled = true }))
            .ForOutboundTarget("http://account-service.npon-apps.svc.cluster.local:40004");

        var accountInterceptor = new TrackerGrpcLoggingInterceptor(
            accountSpy,
            NullLogger<TrackerGrpcLoggingInterceptor>.Instance,
            options: Options.Create(new TrackerPipelineOptions { ServiceName = "AccountService", Enabled = true }));

        using var rootScope = TraceContext.BeginScope(
            explicitTraceId: "0123456789abcdef0123456789abcdef",
            explicitCorrelationId: "NP-20261211-210000-ABCDEF");
        string rootSpanId = TraceContext.CurrentSpanId;

        var grpcMethod = new Method<string, string>(
            MethodType.Unary,
            "MicroServices.Account.Service.NpOn.IAccountService.AuthenticationService",
            "Login",
            Marshallers.Create(s => Encoding.UTF8.GetBytes(s), b => Encoding.UTF8.GetString(b)),
            Marshallers.Create(s => Encoding.UTF8.GetBytes(s), b => Encoding.UTF8.GetString(b)));

        var clientContext = new ClientInterceptorContext<string, string>(
            grpcMethod,
            host: null,
            new CallOptions(new Metadata()));

        Metadata? capturedOutboundHeaders = null;
        var call = ssoInterceptor.AsyncUnaryCall(
            "login-req",
            clientContext,
            (_, ctx) =>
            {
                capturedOutboundHeaders = ctx.Options.Headers;
                return new AsyncUnaryCall<string>(
                    Task.FromResult("login-ok"),
                    Task.FromResult(new Metadata()),
                    () => Status.DefaultSuccess,
                    () => [],
                    () => { });
            });

        string outboundRes = await call.ResponseAsync;
        Assert.Equal("login-ok", outboundRes);
        Assert.NotNull(capturedOutboundHeaders);

        var outboundRecord = Assert.Single(ssoSpy.Records);
        Assert.Equal("SSO", outboundRecord.ServiceName);
        Assert.Equal("AccountService", outboundRecord.TargetService);
        Assert.Equal(
            "http://account-service.npon-apps.svc.cluster.local:40004/MicroServices.Account.Service.NpOn.IAccountService.AuthenticationService/Login",
            outboundRecord.TargetEndpoint);
        Assert.Equal("0123456789abcdef0123456789abcdef", outboundRecord.TraceId);
        Assert.Equal(rootSpanId, outboundRecord.ParentSpanId);
        Assert.False(string.IsNullOrWhiteSpace(outboundRecord.SpanId));
        Assert.NotEqual(rootSpanId, outboundRecord.SpanId);

        // Self-exclusion for TrackerLogService prevents recursive telemetry loops
        var trackerSelfMethod = new Method<string, string>(
            MethodType.Unary,
            "MicroServices.Tracker.Service.NpOn.ITrackerService.TrackerLogService",
            "PushLogs",
            Marshallers.Create(s => Encoding.UTF8.GetBytes(s), b => Encoding.UTF8.GetString(b)),
            Marshallers.Create(s => Encoding.UTF8.GetBytes(s), b => Encoding.UTF8.GetString(b)));
        var selfCall = ssoInterceptor.AsyncUnaryCall(
            "self-log",
            new ClientInterceptorContext<string, string>(trackerSelfMethod, host: null, new CallOptions(new Metadata())),
            (_, _) => new AsyncUnaryCall<string>(
                Task.FromResult("ok"), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { }));
        Assert.Equal("ok", await selfCall.ResponseAsync);
        Assert.Single(ssoSpy.Records);

        var serverContext = new FakeServerCallContext(
            method: "/MicroServices.Account.Service.NpOn.IAccountService.AuthenticationService/Login",
            host: "account-service.npon-apps.svc.cluster.local:40004",
            peer: "ipv4:10.42.0.10:51234",
            requestHeaders: capturedOutboundHeaders!);

        string inboundRes = await accountInterceptor.UnaryServerHandler(
            "login-req",
            serverContext,
            (_, _) => Task.FromResult("login-ok"));
        Assert.Equal("login-ok", inboundRes);

        var inboundRecord = Assert.Single(accountSpy.Records);
        Assert.Equal("AccountService", inboundRecord.ServiceName);
        Assert.Equal("0123456789abcdef0123456789abcdef", inboundRecord.TraceId);
        Assert.Equal(outboundRecord.SpanId, inboundRecord.ParentSpanId);
        Assert.False(string.IsNullOrWhiteSpace(inboundRecord.SpanId));
        Assert.NotEqual(outboundRecord.SpanId, inboundRecord.SpanId);
    }

    [Fact]
    public void Simulation07_TraceContextLogEnricher_EnrichesSerilogEventsWithActiveTraceAndCorrelationId()
    {
        var enricher = new TraceContextLogEnricher();
        var logEvent = new Serilog.Events.LogEvent(
            DateTimeOffset.UtcNow,
            Serilog.Events.LogEventLevel.Information,
            exception: null,
            new Serilog.Events.MessageTemplate([]),
            []);

        var propFactory = new SimpleSerilogPropertyFactory();
        using var scope = TraceContext.BeginScope(
            traceparent: "00-fedcba9876543210fedcba9876543210-1122334455667788-01",
            explicitCorrelationId: "NP-20261211-210500-LOKI99");

        enricher.Enrich(logEvent, propFactory);

        Assert.Equal("\"fedcba9876543210fedcba9876543210\"", logEvent.Properties[TraceContextLogEnricher.TraceIdPropertyName].ToString());
        Assert.Equal("\"1122334455667788\"", logEvent.Properties[TraceContextLogEnricher.ParentSpanIdPropertyName].ToString());
        Assert.Equal("\"NP-20261211-210500-LOKI99\"", logEvent.Properties[TraceContextLogEnricher.CorrelationIdPropertyName].ToString());
        Assert.Equal($"\"{TraceContext.CurrentSpanId}\"", logEvent.Properties[TraceContextLogEnricher.SpanIdPropertyName].ToString());
    }

    private static HttpContext CreateHttpContext(
        string method,
        string path,
        string? queryString = null,
        string? jsonBody = null,
        string traceId = "trace-test",
        string accountId = "acc-test")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Method = method;
        context.Request.Scheme = "https";
        context.Request.Path = path;
        if (!string.IsNullOrEmpty(queryString))
        {
            context.Request.QueryString = new QueryString(queryString);
        }

        context.Request.Headers[TrackerPipelineConstants.TraceIdHeader] = traceId;
        context.Request.Headers[TrackerPipelineConstants.CorrelationIdHeader] = $"corr-{traceId}";
        context.User = new ClaimsPrincipal(
            new ClaimsIdentity(
                [new Claim(TrackerPipelineConstants.JwtSubClaim, accountId)],
                authenticationType: "TestAuth"));

        if (!string.IsNullOrEmpty(jsonBody))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = bytes.Length;
        }

        return context;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
                return true;
            await Task.Delay(25);
        }

        return predicate();
    }

    private sealed class ToggleShipper : ITrackerLogBatchShipper
    {
        public bool ShouldSucceed { get; set; } = true;
        public ConcurrentQueue<TrackerTelemetryRecord> Shipped { get; } = new();

        public Task<bool> ShipBatchAsync(
            IReadOnlyList<TrackerTelemetryRecord> batch,
            CancellationToken cancellationToken = default)
        {
            if (!ShouldSucceed)
                return Task.FromResult(false);

            foreach (var r in batch)
                Shipped.Enqueue(r);
            return Task.FromResult(true);
        }
    }

    private sealed class SimpleSerilogPropertyFactory : Serilog.Core.ILogEventPropertyFactory
    {
        public Serilog.Events.LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false) =>
            new(name, new Serilog.Events.ScalarValue(value));
    }

    private sealed class FakeServerCallContext(
        string method,
        string host,
        string peer,
        Metadata requestHeaders) : ServerCallContext
    {
        protected override string MethodCore => method;
        protected override string HostCore => host;
        protected override string PeerCore => peer;
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
        protected override Metadata RequestHeadersCore => requestHeaders;
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; } = Status.DefaultSuccess;
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("test", new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotImplementedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }

    private sealed class SpyTrackerLogPublisher : ITrackerLogPublisher
    {
        public List<TrackerTelemetryRecord> Records { get; } = [];

        public bool TryPublish(TrackerTelemetryRecord record)
        {
            lock (Records)
            {
                Records.Add(record);
            }

            return true;
        }

        public long GetDroppedCount(ETrackerPipelineSeverity severity) => 0;
    }
}
