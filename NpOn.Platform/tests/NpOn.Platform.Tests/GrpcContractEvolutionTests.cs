using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.ServiceModel;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using Xunit.Abstractions;

namespace NpOn.Platform.Tests;

[Collection("GcBenchmark")]
public sealed class GrpcContractEvolutionTests(ITestOutputHelper output)
{
    static GrpcContractEvolutionTests()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
    }

    [Fact]
    public void GrpcOperationVersionAttribute_ValidatesAndStoresProperties()
    {
        Assert.Throws<ArgumentNullException>(() => new GrpcOperationVersionAttribute(null!));
        Assert.Throws<ArgumentException>(() => new GrpcOperationVersionAttribute("   "));

        var attr = new GrpcOperationVersionAttribute(" v1 ")
        {
            Deprecated = true,
            ReplacementOperation = "ExecuteV2",
            SunsetDate = "2027-06-30"
        };

        Assert.Equal("v1", attr.Version);
        Assert.True(attr.Deprecated);
        Assert.Equal("ExecuteV2", attr.ReplacementOperation);
        Assert.Equal("2027-06-30", attr.SunsetDate);
    }

    [Fact]
    public void FluentExtensions_AddAndWithContractEvolutionTelemetry_AreIdempotent()
    {
        var services = new ServiceCollection();
        services.AddNpOnCodeFirstGrpc()
            .WithContractEvolutionTelemetry()
            .WithContractEvolutionTelemetry();
        services.AddNpOnGrpcContractEvolutionTelemetry();

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var grpcOptions = provider.GetRequiredService<IOptions<GrpcServiceOptions>>().Value;
        int registrations = grpcOptions.Interceptors.Count(
            static r => r.Type == typeof(GrpcContractVersionTelemetryInterceptor));

        Assert.Equal(1, registrations);
        Assert.NotNull(provider.GetRequiredService<GrpcContractVersionTelemetryInterceptor>());
    }

    [Fact]
    public async Task Interceptor_DeprecatedOperation_EmitsCounter_AppendsHeadersAndTrailers_AndLogsWarning()
    {
        const string serviceName = "npon.platform.test.ContractEvolutionUnit";
        var logger = new CapturingLogger<GrpcContractVersionTelemetryInterceptor>();
        using var interceptor = new GrpcContractVersionTelemetryInterceptor(logger);

        var observations = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = StartCounterListener(serviceName, observations);

        Endpoint deprecatedEndpoint = CreateEndpoint<VersionedContractServiceImpl>(
            serviceName,
            "ExecuteV1");
        ServerCallContext context = CreateServerCallContext(
            $"/{serviceName}/ExecuteV1",
            deprecatedEndpoint,
            out List<Metadata> writtenHeaders);

        CommonResponse<string> result = await interceptor.UnaryServerHandler(
            new CommonQuery(),
            context,
            static (_, _) =>
            {
                var r = new CommonResponse<string> { Data = "v1-ok" };
                r.SetSuccess();
                return Task.FromResult(r);
            });

        Assert.True(result.Status);
        Assert.Equal("v1-ok", result.Data);

        // Response headers
        Assert.Single(writtenHeaders);
        Assert.Equal("true", writtenHeaders[0].GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));
        Assert.Equal("ExecuteV2", writtenHeaders[0].GetValue(GrpcContractVersionTelemetryInterceptor.SunsetReplacementHeaderName));
        Assert.Equal("2027-03-01", writtenHeaders[0].GetValue(GrpcContractVersionTelemetryInterceptor.SunsetDateHeaderName));

        // Response trailers
        Assert.Equal("true", context.ResponseTrailers.GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));
        Assert.Equal("ExecuteV2", context.ResponseTrailers.GetValue(GrpcContractVersionTelemetryInterceptor.SunsetReplacementHeaderName));
        Assert.Equal("2027-03-01", context.ResponseTrailers.GetValue(GrpcContractVersionTelemetryInterceptor.SunsetDateHeaderName));

        // Structured warning logged
        Assert.Contains(logger.Entries, static e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("[GRPC DEPRECATED OPERATION]", StringComparison.Ordinal));

        // OpenTelemetry counter emission
        Assert.Single(observations);
        Assert.Equal(1L, observations[0].Value);
        Assert.Equal(serviceName, observations[0].Tags["grpc.service"]);
        Assert.Equal("ExecuteV1", observations[0].Tags["grpc.method"]);
        Assert.Equal("v1", observations[0].Tags["contract.version"]);
        Assert.Equal("true", observations[0].Tags["contract.deprecated"]);
    }

    [Fact]
    public async Task Interceptor_ObsoleteWithoutVersionAttr_MarksDeprecatedWithUnversionedLabel()
    {
        const string serviceName = "npon.platform.test.ObsoleteOnlyUnit";
        var logger = new CapturingLogger<GrpcContractVersionTelemetryInterceptor>();
        using var interceptor = new GrpcContractVersionTelemetryInterceptor(logger);

        var observations = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = StartCounterListener(serviceName, observations);

        Endpoint obsoleteEndpoint = CreateEndpoint<VersionedContractServiceImpl>(
            serviceName,
            "LegacyObsolete");
        ServerCallContext context = CreateServerCallContext(
            $"/{serviceName}/LegacyObsolete",
            obsoleteEndpoint,
            out List<Metadata> writtenHeaders);

        await interceptor.UnaryServerHandler(
            new CommonQuery(),
            context,
            static (_, _) => Task.FromResult(new CommonResponse<string> { Status = true }));

        Assert.Single(writtenHeaders);
        Assert.Equal("true", writtenHeaders[0].GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));
        Assert.Null(writtenHeaders[0].GetValue(GrpcContractVersionTelemetryInterceptor.SunsetReplacementHeaderName));

        Assert.Single(observations);
        Assert.Equal("unversioned", observations[0].Tags["contract.version"]);
        Assert.Equal("true", observations[0].Tags["contract.deprecated"]);
    }

    [Fact]
    public async Task Interceptor_NonDeprecatedV2AndUnversionedFastPath_EmitCounterWithZeroDeprecationHeadersOrWarnings()
    {
        const string serviceName = "npon.platform.test.NonDeprecatedUnit";
        var logger = new CapturingLogger<GrpcContractVersionTelemetryInterceptor>();
        using var interceptor = new GrpcContractVersionTelemetryInterceptor(logger);

        var observations = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = StartCounterListener(serviceName, observations);

        Endpoint v2Endpoint = CreateEndpoint<VersionedContractServiceImpl>(serviceName, "ExecuteV2");
        ServerCallContext v2Context = CreateServerCallContext(
            $"/{serviceName}/ExecuteV2",
            v2Endpoint,
            out List<Metadata> v2Headers);

        await interceptor.UnaryServerHandler(
            new CommonQuery(),
            v2Context,
            static (_, _) => Task.FromResult(new CommonResponse<string> { Status = true }));

        Endpoint unversionedEndpoint = CreateEndpoint<VersionedContractServiceImpl>(serviceName, "Ping");
        ServerCallContext unversionedContext = CreateServerCallContext(
            $"/{serviceName}/Ping",
            unversionedEndpoint,
            out List<Metadata> unversionedHeaders);

        await interceptor.UnaryServerHandler(
            new CommonQuery(),
            unversionedContext,
            static (_, _) => Task.FromResult(new CommonResponse<string> { Status = true }));

        Assert.Empty(v2Headers);
        Assert.Empty(v2Context.ResponseTrailers);
        Assert.Empty(unversionedHeaders);
        Assert.Empty(unversionedContext.ResponseTrailers);
        Assert.Empty(logger.Entries);

        Assert.Equal(2, observations.Count);
        Assert.Equal("v2", observations[0].Tags["contract.version"]);
        Assert.Equal("false", observations[0].Tags["contract.deprecated"]);
        Assert.Equal("unversioned", observations[1].Tags["contract.version"]);
        Assert.Equal("false", observations[1].Tags["contract.deprecated"]);
    }

    [Fact]
    public async Task RealKestrelHttp2_WithContractEvolutionTelemetry_CapturesDeprecatedHeadersAndCounters()
    {
        const string serviceName = "npon.platform.test.KestrelContractEvolution";
        var observations = new List<(long Value, Dictionary<string, object?> Tags)>();
        using var listener = StartCounterListener(serviceName, observations);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2));
        builder.Services
            .AddNpOnCodeFirstGrpc(o => o.EnableUnencrypted = true)
            .WithContractEvolutionTelemetry();

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.MapGrpcService<KestrelVersionedContractImpl>();
        await app.StartAsync();

        string address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();

        var headerCapture = new CapturingClientHeaderInterceptor();
        using GrpcChannel channel = GrpcChannel.ForAddress(address);
        IKestrelVersionedContract client = channel
            .Intercept(headerCapture)
            .CreateGrpcService<IKestrelVersionedContract>();

        CommonResponse<string> v1Res = await client.ExecuteV1(new CommonQuery { Object = "legacy" });
        Assert.True(v1Res.Status);
        Assert.Equal("v1:legacy", v1Res.Data);
        Assert.Equal("true", headerCapture.LastHeaders?.GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));
        Assert.Equal("ExecuteV2", headerCapture.LastHeaders?.GetValue(GrpcContractVersionTelemetryInterceptor.SunsetReplacementHeaderName));

        CommonResponse<string> v2Res = await client.ExecuteV2(new CommonQuery { Object = "modern" });
        Assert.True(v2Res.Status);
        Assert.Equal("v2:modern", v2Res.Data);
        Assert.Null(headerCapture.LastHeaders?.GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));

        Assert.Equal(2, observations.Count);
        Assert.Equal("v1", observations[0].Tags["contract.version"]);
        Assert.Equal("true", observations[0].Tags["contract.deprecated"]);
        Assert.Equal("v2", observations[1].Tags["contract.version"]);
        Assert.Equal("false", observations[1].Tags["contract.deprecated"]);
    }

    [Fact]
    public async Task HotPath_TenThousandIterations_NonDeprecatedFastPath_ZeroGen2AndHighThroughput()
    {
        const string serviceName = "npon.platform.test.HotPathBench";
        const int iterations = 10_000;

        var logger = new CapturingLogger<GrpcContractVersionTelemetryInterceptor>();
        using var interceptor = new GrpcContractVersionTelemetryInterceptor(logger);

        long totalRecorded = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, mListener) =>
        {
            if (instrument.Meter.Name == GrpcContractVersionTelemetryInterceptor.MeterName &&
                instrument.Name == GrpcContractVersionTelemetryInterceptor.OperationCallsCounterName)
            {
                mListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            for (int i = 0; i < tags.Length; i++)
            {
                if (tags[i].Key == "grpc.service" &&
                    string.Equals(tags[i].Value as string, serviceName, StringComparison.Ordinal))
                {
                    Interlocked.Add(ref totalRecorded, measurement);
                    break;
                }
            }
        });
        listener.Start();

        Endpoint v2Endpoint = CreateEndpoint<VersionedContractServiceImpl>(serviceName, "ExecuteV2");
        ServerCallContext context = CreateServerCallContext($"/{serviceName}/ExecuteV2", v2Endpoint, out _);
        var query = new CommonQuery();
        Task<CommonResponse<string>> cachedResponse = Task.FromResult(new CommonResponse<string> { Status = true, Data = "ok" });
        UnaryServerMethod<CommonQuery, CommonResponse<string>> continuation = (_, _) => cachedResponse;

        // Warmup cache (reflection runs ONLY on iteration 0)
        for (int i = 0; i < 100; i++)
        {
            await interceptor.UnaryServerHandler(query, context, continuation);
        }

        int g0 = 0;
        int g1 = 0;
        int g2 = 0;
        double opsPerSec = 0;
        double threadAllocKb = 0;

        // Other test classes in NpOn.Platform.Tests run in parallel and invoke GC.Collect(2, Forced).
        // Retry measurement up to 5 times only if an external process-wide GC.Collect(2) fired while this thread allocated 0 bytes.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Interlocked.Exchange(ref totalRecorded, 0);

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();

            for (int i = 0; i < iterations; i++)
            {
                Task<CommonResponse<string>> task = interceptor.UnaryServerHandler(query, context, continuation);
                if (!task.IsCompletedSuccessfully)
                    await task;
            }

            long elapsedTicks = Stopwatch.GetTimestamp() - start;
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            g0 = GC.CollectionCount(0) - g0Before;
            g1 = GC.CollectionCount(1) - g1Before;
            g2 = GC.CollectionCount(2) - g2Before;

            double seconds = elapsedTicks / (double)Stopwatch.Frequency;
            opsPerSec = iterations / Math.Max(seconds, 1e-9);
            threadAllocKb = allocDelta / 1024.0;

            if (g2 == 0 || allocDelta > 0)
                break;

            await Task.Delay(50);
        }

        string summary =
            $"[CONTRACT-EVO-BENCH] GrpcContractVersionTelemetryInterceptor (non-deprecated fast-path) | Ops={iterations} | Throughput={opsPerSec:N0} ops/s | Gen0={g0} Gen1={g1} Gen2={g2} | ThreadAlloc={threadAllocKb:F2} KB";
        output.WriteLine(summary);
        Console.WriteLine(summary);

        Assert.Equal(iterations, Interlocked.Read(ref totalRecorded));
        Assert.Equal(0, g2);
        Assert.True(opsPerSec > 10_000, $"Expected > 10,000 ops/s, actual {opsPerSec:N0}");
        Assert.True(threadAllocKb < 1.0, $"Expected zero-allocation hot-path, actual {threadAllocKb:F2} KB");
    }

    // =========================================================================
    // Test Doubles & Helpers
    // =========================================================================

    [ServiceContract(Name = "npon.platform.test.ContractEvolutionUnit")]
    public interface IVersionedUnitContract
    {
        [OperationContract]
        [GrpcOperationVersion("v1", Deprecated = true, ReplacementOperation = "ExecuteV2", SunsetDate = "2027-03-01")]
        Task<CommonResponse<string>> ExecuteV1(CommonQuery query);

        [OperationContract]
        [GrpcOperationVersion("v2")]
        Task<CommonResponse<string>> ExecuteV2(CommonQuery query);

        [OperationContract]
        [Obsolete("Legacy method without GrpcOperationVersionAttribute")]
        Task<CommonResponse<string>> LegacyObsolete(CommonQuery query);

        [OperationContract]
        Task<CommonResponse<string>> Ping(CommonQuery query);
    }

    public sealed class VersionedContractServiceImpl : IVersionedUnitContract
    {
        public Task<CommonResponse<string>> ExecuteV1(CommonQuery query) =>
            Task.FromResult(new CommonResponse<string> { Status = true, Data = "v1" });

        public Task<CommonResponse<string>> ExecuteV2(CommonQuery query) =>
            Task.FromResult(new CommonResponse<string> { Status = true, Data = "v2" });

        public Task<CommonResponse<string>> LegacyObsolete(CommonQuery query) =>
            Task.FromResult(new CommonResponse<string> { Status = true, Data = "legacy" });

        public Task<CommonResponse<string>> Ping(CommonQuery query) =>
            Task.FromResult(new CommonResponse<string> { Status = true, Data = "pong" });
    }

    [ServiceContract(Name = "npon.platform.test.KestrelContractEvolution")]
    public interface IKestrelVersionedContract
    {
        [OperationContract]
        [GrpcOperationVersion("v1", Deprecated = true, ReplacementOperation = "ExecuteV2")]
        Task<CommonResponse<string>> ExecuteV1(CommonQuery query);

        [OperationContract]
        [GrpcOperationVersion("v2")]
        Task<CommonResponse<string>> ExecuteV2(CommonQuery query);
    }

    public sealed class KestrelVersionedContractImpl : IKestrelVersionedContract
    {
        public Task<CommonResponse<string>> ExecuteV1(CommonQuery query)
        {
            var r = new CommonResponse<string> { Data = $"v1:{query.Object}" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        public Task<CommonResponse<string>> ExecuteV2(CommonQuery query)
        {
            var r = new CommonResponse<string> { Data = $"v2:{query.Object}" };
            r.SetSuccess();
            return Task.FromResult(r);
        }
    }

    private static MeterListener StartCounterListener(
        string serviceNameFilter,
        List<(long Value, Dictionary<string, object?> Tags)> sink)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, mListener) =>
            {
                if (instrument.Meter.Name == GrpcContractVersionTelemetryInterceptor.MeterName &&
                    instrument.Name == GrpcContractVersionTelemetryInterceptor.OperationCallsCounterName)
                {
                    mListener.EnableMeasurementEvents(instrument);
                }
            }
        };

        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                dict[tag.Key] = tag.Value;
            }

            if (dict.TryGetValue("grpc.service", out object? svc) &&
                string.Equals(svc as string, serviceNameFilter, StringComparison.Ordinal))
            {
                lock (sink)
                {
                    sink.Add((measurement, dict));
                }
            }
        });

        listener.Start();
        return listener;
    }

    private static Endpoint CreateEndpoint<TService>(string serviceName, string methodName)
    {
        var method = new Method<CommonQuery, CommonResponse<string>>(
            MethodType.Unary,
            serviceName,
            methodName,
            Marshallers.Create<CommonQuery>(_ => [], _ => new CommonQuery()),
            Marshallers.Create<CommonResponse<string>>(_ => [], _ => new CommonResponse<string>()));

        var grpcMeta = new GrpcMethodMetadata(typeof(TService), method);
        return new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(grpcMeta),
            $"/{serviceName}/{methodName}");
    }

    private static ServerCallContext CreateServerCallContext(
        string fullMethod,
        Endpoint endpoint,
        out List<Metadata> writtenHeaders)
    {
        var headers = new List<Metadata>();
        writtenHeaders = headers;

        var httpContext = new DefaultHttpContext();
        httpContext.SetEndpoint(endpoint);

        var ctx = new FakeServerCallContext(fullMethod, headers);
        ctx.UserState["__HttpContext"] = httpContext;
        return ctx;
    }

    private sealed class FakeServerCallContext(string method, List<Metadata> writtenHeaders) : ServerCallContext
    {
        protected override string MethodCore => method;
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
        protected override Metadata RequestHeadersCore { get; } = [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; } = Status.DefaultSuccess;
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("test", new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders)
        {
            writtenHeaders.Add(responseHeaders);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingClientHeaderInterceptor : Interceptor
    {
        public Metadata? LastHeaders { get; private set; }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            AsyncUnaryCall<TResponse> call = continuation(request, context);
            Task<TResponse> wrapped = AwaitWithHeadersAsync(call);
            return new AsyncUnaryCall<TResponse>(
                wrapped,
                call.ResponseHeadersAsync,
                call.GetStatus,
                call.GetTrailers,
                call.Dispose);
        }

        private async Task<TResponse> AwaitWithHeadersAsync<TResponse>(AsyncUnaryCall<TResponse> call)
        {
            LastHeaders = await call.ResponseHeadersAsync.ConfigureAwait(false);
            return await call.ResponseAsync.ConfigureAwait(false);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
