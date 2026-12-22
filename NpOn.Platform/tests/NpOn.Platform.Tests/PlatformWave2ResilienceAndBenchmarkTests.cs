using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.ServiceModel;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Grpc.Net.Client.Configuration;
using Grpc.Net.ClientFactory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Grpc.Options;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf;
using ProtoBuf.Grpc.Server;
using Xunit.Abstractions;
using NpOn.Hosting.AspNetCore.Controllers;

namespace NpOn.Platform.Tests;

[CollectionDefinition("GcBenchmark", DisableParallelization = true)]
public sealed class GcBenchmarkCollectionDefinition;

[Collection("GcBenchmark")]
public sealed class PlatformWave2ResilienceAndBenchmarkTests(ITestOutputHelper output)
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class SampleCommonController(
        ILogger<CommonController> logger,
        ContextService contextService) : CommonController(logger, contextService)
    {
        public Task<CommonApiResponse<string>> RunTyped(Func<CommonApiResponse<string>, Task> action)
            => ProcessRequest(action);

        public Task<CommonApiResponse> RunUntyped(Func<CommonApiResponse, Task> action)
            => ProcessRequest(action);
    }

    [ServiceContract(Name = "npon.wave2.LegacyV1Service")]
    public interface ILegacyV1Service
    {
        [OperationContract]
        Task<CommonResponse<string>> LegacyCall(CommonQuery query);
    }

    [ServiceContract(Name = "npon.wave2.ReplacedV2Service")]
    public interface IReplacedV2Service
    {
        [OperationContract]
        Task<CommonResponse<string>> NewV2Call(CommonQuery query);
    }

    public sealed class ReplacedV2ServiceImpl : IReplacedV2Service
    {
        public Task<CommonResponse<string>> NewV2Call(CommonQuery query)
        {
            var resp = new CommonResponse<string> { Data = "v2-ok" };
            resp.SetSuccess();
            return Task.FromResult(resp);
        }
    }

    private static ClientInterceptorContext<CommonQuery, TResponse> CreateUnaryContext<TResponse>(
        string serviceName = "LegacyV1Service",
        string methodName = "LegacyCall")
        where TResponse : class
    {
        var marshallerReq = Marshallers.Create<CommonQuery>(_ => [], _ => new CommonQuery());
        var marshallerResp = Marshallers.Create<TResponse>(_ => [], _ => default!);
        var method = new Method<CommonQuery, TResponse>(
            MethodType.Unary,
            serviceName,
            methodName,
            marshallerReq,
            marshallerResp);
        return new ClientInterceptorContext<CommonQuery, TResponse>(method, "127.0.0.1:40099", new CallOptions());
    }

    private static AsyncUnaryCall<TResponse> FailingUnaryCall<TResponse>(Exception ex)
        => new(
            Task.FromException<TResponse>(ex),
            Task.FromResult(new Metadata()),
            () => new Status(StatusCode.Unknown, ex.Message),
            () => new Metadata(),
            static () => { });

    // --- 1. ResilientGrpcInterceptor NRE Fix + Dead Pod + Contract Mismatch ---

    [Fact]
    public async Task ResilientGrpcInterceptor_WhenFallbackFactoryNull_NeverReturnsNullCommonResponse_OnUnavailableOrDeadlineExceeded()
    {
        var logger = new CapturingLogger<ResilientGrpcInterceptor>();
        int outboxBuffered = 0;
        var options = new ResilientGrpcClientOptions
        {
            AllowGracefulDegradation = true,
            EnableSagaOutboxFallback = true,
            FallbackFactory = null,
            OnSagaOutboxRecorded = (_, _, _) => Interlocked.Increment(ref outboxBuffered)
        };
        var interceptor = new ResilientGrpcInterceptor(logger, options, "http://v1-dead-pod:40004");

        // 1. AsyncUnaryCall<CommonResponse<string>> with StatusCode.Unavailable
        var ctxTyped = CreateUnaryContext<CommonResponse<string>>();
        AsyncUnaryCall<CommonResponse<string>> unavailableCall = interceptor.AsyncUnaryCall(
            new CommonQuery(),
            ctxTyped,
            (_, _) => FailingUnaryCall<CommonResponse<string>>(
                new RpcException(new Status(StatusCode.Unavailable, "Connect failed"))));

        CommonResponse<string> unavailableResp = await unavailableCall.ResponseAsync;
        Assert.NotNull(unavailableResp);
        Assert.False(unavailableResp.Status);
        Assert.Equal(EErrorCode.GrpcUnavailable, unavailableResp.ErrorCode);
        Assert.NotEmpty(unavailableResp.ErrorMessages!);
        Assert.Equal(1, outboxBuffered);

        // 2. AsyncUnaryCall<CommonResponse> with StatusCode.DeadlineExceeded
        var ctxBase = CreateUnaryContext<CommonResponse>();
        AsyncUnaryCall<CommonResponse> timeoutCall = interceptor.AsyncUnaryCall(
            new CommonQuery(),
            ctxBase,
            (_, _) => FailingUnaryCall<CommonResponse>(
                new RpcException(new Status(StatusCode.DeadlineExceeded, "Deadline exceeded"))));

        CommonResponse timeoutResp = await timeoutCall.ResponseAsync;
        Assert.NotNull(timeoutResp);
        Assert.False(timeoutResp.Status);
        Assert.Equal(EErrorCode.GrpcDeadlineExceeded, timeoutResp.ErrorCode);
        Assert.Equal(2, outboxBuffered);

        // 3. BlockingUnaryCall<CommonApiResponse<string>> with HttpRequestException
        var ctxApi = CreateUnaryContext<CommonApiResponse<string>>();
        CommonApiResponse<string> apiResp = interceptor.BlockingUnaryCall(
            new CommonQuery(),
            ctxApi,
            (_, _) => throw new HttpRequestException("Connection refused"));

        Assert.NotNull(apiResp);
        Assert.False(apiResp.Status);
        Assert.Equal(EErrorCode.GrpcUnavailable, apiResp.ErrorCode);
        Assert.Equal(3, outboxBuffered);
    }

    [Fact]
    public async Task ResilientGrpcInterceptor_OnContractMismatch_UnimplementedAndProtoException_LogsStructuredWarning_NeverBuffersOutbox_AndRespectsOption()
    {
        var logger = new CapturingLogger<ResilientGrpcInterceptor>();
        int outboxBuffered = 0;
        var degradeOpts = new ResilientGrpcClientOptions
        {
            AllowGracefulDegradation = true,
            DegradeOnContractMismatch = true,
            EnableSagaOutboxFallback = true,
            FallbackFactory = null,
            OnSagaOutboxRecorded = (_, _, _) => Interlocked.Increment(ref outboxBuffered)
        };
        var interceptor = new ResilientGrpcInterceptor(logger, degradeOpts, "http://v2-pod:40004");

        // 1. StatusCode.Unimplemented -> non-null CommonResponse<string> with GrpcUnimplemented, zero outbox buffering, structured warning
        var ctx = CreateUnaryContext<CommonResponse<string>>("LegacyV1Service", "LegacyCall");
        CommonResponse<string> unimplResp = await interceptor.AsyncUnaryCall(
            new CommonQuery(),
            ctx,
            (_, _) => FailingUnaryCall<CommonResponse<string>>(
                new RpcException(new Status(StatusCode.Unimplemented, "Method is unimplemented.")))).ResponseAsync;

        Assert.NotNull(unimplResp);
        Assert.False(unimplResp.Status);
        Assert.Equal(EErrorCode.GrpcUnimplemented, unimplResp.ErrorCode);
        Assert.Equal(0, outboxBuffered);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("[GRPC CONTRACT MISMATCH]", StringComparison.Ordinal));

        // 2. ProtoBuf.ProtoException (wire-tag mismatch) -> non-null CommonResponse<string> with GrpcInternal, zero outbox buffering
        logger.Entries.Clear();
        CommonResponse<string> protoResp = await interceptor.AsyncUnaryCall(
            new CommonQuery(),
            ctx,
            (_, _) => FailingUnaryCall<CommonResponse<string>>(
                new ProtoException("Invalid wire-type (Varint); this usually means you have over-written a file without truncating or setting the length"))).ResponseAsync;

        Assert.NotNull(protoResp);
        Assert.False(protoResp.Status);
        Assert.Equal(EErrorCode.GrpcInternal, protoResp.ErrorCode);
        Assert.Equal(0, outboxBuffered);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("[GRPC CONTRACT MISMATCH]", StringComparison.Ordinal));

        // 3. StatusCode.Internal wrapping deserialization detail -> treated as contract mismatch
        logger.Entries.Clear();
        CommonResponse<string> wireInternalResp = await interceptor.AsyncUnaryCall(
            new CommonQuery(),
            ctx,
            (_, _) => FailingUnaryCall<CommonResponse<string>>(
                new RpcException(new Status(StatusCode.Internal, "Error deserializing response message.")))).ResponseAsync;

        Assert.NotNull(wireInternalResp);
        Assert.False(wireInternalResp.Status);
        Assert.Equal(EErrorCode.GrpcInternal, wireInternalResp.ErrorCode);
        Assert.Equal(0, outboxBuffered);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("[GRPC CONTRACT MISMATCH]", StringComparison.Ordinal));

        // 4. When DegradeOnContractMismatch = false -> logs structured warning AND rethrows (never silently swallowed)
        var strictLogger = new CapturingLogger<ResilientGrpcInterceptor>();
        var strictInterceptor = new ResilientGrpcInterceptor(
            strictLogger,
            new ResilientGrpcClientOptions
            {
                AllowGracefulDegradation = true,
                DegradeOnContractMismatch = false
            },
            "http://v2-pod:40004");

        RpcException thrown = await Assert.ThrowsAsync<RpcException>(() =>
            strictInterceptor.AsyncUnaryCall(
                new CommonQuery(),
                ctx,
                (_, _) => FailingUnaryCall<CommonResponse<string>>(
                    new RpcException(new Status(StatusCode.Unimplemented, "Removed in v2")))).ResponseAsync);

        Assert.Equal(StatusCode.Unimplemented, thrown.StatusCode);
        Assert.Contains(strictLogger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("[GRPC CONTRACT MISMATCH]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndToEndLoopback_ResilientGrpcClient_HandlesChangedContractUnimplemented_AndDeadPodUnavailable_Fast()
    {
        // Start a real HTTP/2 gRPC server hosting ONLY ReplacedV2ServiceImpl (LegacyV1Service is removed -> StatusCode.Unimplemented)
        var serverBuilder = WebApplication.CreateBuilder();
        serverBuilder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2);
        });
        serverBuilder.Services.AddNpOnGrpc(o => o.EnableUnencrypted = true);

        await using WebApplication server = serverBuilder.Build();
        server.MapGrpcService<ReplacedV2ServiceImpl>();
        await server.StartAsync();

        try
        {
            string v2Address = server.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();

            AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

            // 1. Client calls LegacyV1Service against v2 server -> StatusCode.Unimplemented -> degraded to non-null CommonResponse<string> WITHOUT retries!
            var v2ClientServices = new ServiceCollection();
            v2ClientServices.AddLogging();
            v2ClientServices.AddHttpContextAccessor();
            v2ClientServices.AddNpOnGrpc(o =>
            {
                o.EnableUnencrypted = true;
                o.MaxRetryAttempts = 3;
                o.InitialRetryBackoffMs = 50;
                o.MaxRetryBackoffMs = 150;
            });
            v2ClientServices.AddScoped(_ => new GrpcHeaderConfig(EGrpcEndUseType.InternalServer, null, null, "TestGateway"));
            v2ClientServices.RegisterResilientGrpcClient<ILegacyV1Service>(v2Address, o =>
            {
                o.AllowGracefulDegradation = true;
                o.DegradeOnContractMismatch = true;
            });

            using ServiceProvider v2Sp = v2ClientServices.BuildServiceProvider();
            using IServiceScope v2Scope = v2Sp.CreateScope();
            ILegacyV1Service legacyClient = v2Scope.ServiceProvider.GetRequiredService<ILegacyV1Service>();

            var swUnimpl = Stopwatch.StartNew();
            CommonResponse<string> unimplResult = await legacyClient.LegacyCall(new CommonQuery());
            swUnimpl.Stop();

            Assert.NotNull(unimplResult);
            Assert.False(unimplResult.Status);
            Assert.Equal(EErrorCode.GrpcUnimplemented, unimplResult.ErrorCode);
            Assert.True(swUnimpl.ElapsedMilliseconds < 2000, $"Unimplemented should fail fast without retries; took {swUnimpl.ElapsedMilliseconds}ms");

            // 2. Client calls a dead pod port -> bounded fast retries -> degraded to non-null CommonResponse<string> (GrpcUnavailable)
            int unusedPort;
            using (var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            }

            var deadClientServices = new ServiceCollection();
            deadClientServices.AddLogging();
            deadClientServices.AddHttpContextAccessor();
            deadClientServices.AddNpOnGrpc(o =>
            {
                o.EnableUnencrypted = true;
                o.MaxRetryAttempts = 3;
                o.InitialRetryBackoffMs = 50;
                o.MaxRetryBackoffMs = 150;
            });
            deadClientServices.AddScoped(_ => new GrpcHeaderConfig(EGrpcEndUseType.InternalServer, null, null, "TestGateway"));
            deadClientServices.RegisterResilientGrpcClient<ILegacyV1Service>($"http://127.0.0.1:{unusedPort}", o =>
            {
                o.AllowGracefulDegradation = true;
            });

            using ServiceProvider deadSp = deadClientServices.BuildServiceProvider();
            using IServiceScope deadScope = deadSp.CreateScope();
            ILegacyV1Service deadClient = deadScope.ServiceProvider.GetRequiredService<ILegacyV1Service>();

            var swDead = Stopwatch.StartNew();
            CommonResponse<string> deadResult = await deadClient.LegacyCall(new CommonQuery());
            swDead.Stop();

            Assert.NotNull(deadResult);
            Assert.False(deadResult.Status);
            Assert.Equal(EErrorCode.GrpcUnavailable, deadResult.ErrorCode);
            Assert.True(swDead.ElapsedMilliseconds < 3000, $"Dead pod with bounded retries should complete fast (<3s); took {swDead.ElapsedMilliseconds}ms");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    // --- 2. Configurable Faster Retry Policy ---

    [Fact]
    public void SharedGrpcClientResolver_BuildDefaultMethodConfig_UsesFasterConfigurableDefaults_AndOnlyRetriesUnavailable()
    {
        var defaultOpts = new NpOnGrpcOptions();
        MethodConfig defaultConfig = SharedGrpcClientResolverExtensions.BuildDefaultMethodConfig(defaultOpts);

        Assert.NotNull(defaultConfig.RetryPolicy);
        Assert.Equal(3, defaultConfig.RetryPolicy!.MaxAttempts);
        Assert.Equal(TimeSpan.FromMilliseconds(200), defaultConfig.RetryPolicy.InitialBackoff);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), defaultConfig.RetryPolicy.MaxBackoff);
        Assert.Equal(1.5, defaultConfig.RetryPolicy.BackoffMultiplier);

        // ONLY StatusCode.Unavailable may be retried — NEVER Unimplemented, InvalidArgument, PermissionDenied, Unauthenticated, Internal
        StatusCode[] retryable = defaultConfig.RetryPolicy.RetryableStatusCodes.ToArray();
        Assert.Single(retryable);
        Assert.Equal(StatusCode.Unavailable, retryable[0]);

        // Custom retry config applies cleanly
        var customConfig = SharedGrpcClientResolverExtensions.BuildDefaultMethodConfig(new NpOnGrpcOptions
        {
            MaxRetryAttempts = 2,
            InitialRetryBackoffMs = 100,
            MaxRetryBackoffMs = 400,
            RetryBackoffMultiplier = 2.0
        });
        Assert.NotNull(customConfig.RetryPolicy);
        Assert.Equal(2, customConfig.RetryPolicy!.MaxAttempts);
        Assert.Equal(TimeSpan.FromMilliseconds(100), customConfig.RetryPolicy.InitialBackoff);
        Assert.Equal(TimeSpan.FromMilliseconds(400), customConfig.RetryPolicy.MaxBackoff);
        Assert.Equal(2.0, customConfig.RetryPolicy.BackoffMultiplier);

        // MaxRetryAttempts == 1 disables RetryPolicy cleanly (avoiding grpc-dotnet MaxAttempts < 2 throw)
        var disabledConfig = SharedGrpcClientResolverExtensions.BuildDefaultMethodConfig(new NpOnGrpcOptions
        {
            MaxRetryAttempts = 1
        });
        Assert.Null(disabledConfig.RetryPolicy);
    }

    // --- 3. CommonController gRPC Status Mapping + X-Upstream-Grpc-Status Header ---

    [Theory]
    [InlineData(StatusCode.Unauthenticated, EErrorCode.Unauthorized, "Unauthenticated")]
    [InlineData(StatusCode.Unavailable, EErrorCode.GrpcUnavailable, "Unavailable")]
    [InlineData(StatusCode.DeadlineExceeded, EErrorCode.GrpcDeadlineExceeded, "DeadlineExceeded")]
    [InlineData(StatusCode.Unimplemented, EErrorCode.GrpcUnimplemented, "Unimplemented")]
    [InlineData(StatusCode.PermissionDenied, EErrorCode.GrpcPermissionDenied, "PermissionDenied")]
    [InlineData(StatusCode.InvalidArgument, EErrorCode.NullRequestExceptions, "InvalidArgument")]
    [InlineData(StatusCode.NotFound, EErrorCode.GrpcNotFound, "NotFound")]
    [InlineData(StatusCode.Internal, EErrorCode.GrpcInternal, "Internal")]
    public async Task CommonController_HandlerException_MapsRpcStatusCodesAndSetsUpstreamHeader_WithoutLeakingDetails(
        StatusCode grpcStatus,
        EErrorCode expectedErrorCode,
        string expectedHeaderValue)
    {
        const string secretInternalDetail = "INTERNAL_STACK_SECRET_TOKEN_XYZ";
        var httpContext = new DefaultHttpContext();
        var contextService = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = httpContext },
            new JwksKeyProvider(),
            Options.Create(new EdgeSecurityOptions()));
        var controller = new SampleCommonController(NullLogger<CommonController>.Instance, contextService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        CommonApiResponse<string> typedResp = await controller.RunTyped(_ =>
            throw new RpcException(new Status(grpcStatus, secretInternalDetail)));

        Assert.False(typedResp.Status);
        Assert.Equal(expectedErrorCode, typedResp.ErrorCode);
        Assert.Equal(expectedHeaderValue, httpContext.Response.Headers[CommonController.UpstreamGrpcStatusHeaderName].ToString());
        Assert.DoesNotContain(secretInternalDetail, string.Join(" ", typedResp.ErrorMessages), StringComparison.Ordinal);

        // Verify untyped overload maps identically
        var untypedHttpCtx = new DefaultHttpContext();
        var untypedController = new SampleCommonController(
            NullLogger<CommonController>.Instance,
            new ContextService(
                NullLogger<ContextService>.Instance,
                new HttpContextAccessor { HttpContext = untypedHttpCtx },
                new JwksKeyProvider(),
                Options.Create(new EdgeSecurityOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = untypedHttpCtx }
        };

        CommonApiResponse untypedResp = await untypedController.RunUntyped(_ =>
            throw new RpcException(new Status(grpcStatus, secretInternalDetail)));

        Assert.False(untypedResp.Status);
        Assert.Equal(expectedErrorCode, untypedResp.ErrorCode);
        Assert.Equal(expectedHeaderValue, untypedHttpCtx.Response.Headers[CommonController.UpstreamGrpcStatusHeaderName].ToString());
    }

    [Fact]
    public async Task CommonController_HandlerException_MapsProtoExceptionToGrpcInternalAndContractMismatchHeader()
    {
        var httpContext = new DefaultHttpContext();
        var controller = new SampleCommonController(
            NullLogger<CommonController>.Instance,
            new ContextService(
                NullLogger<ContextService>.Instance,
                new HttpContextAccessor { HttpContext = httpContext },
                new JwksKeyProvider(),
                Options.Create(new EdgeSecurityOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        CommonApiResponse<string> resp = await controller.RunTyped(_ =>
            throw new ProtoException("Invalid wire-type 7 for tag 3"));

        Assert.False(resp.Status);
        Assert.Equal(EErrorCode.GrpcInternal, resp.ErrorCode);
        Assert.Equal("ContractMismatch", httpContext.Response.Headers[CommonController.UpstreamGrpcStatusHeaderName].ToString());
    }

    // --- 4. Platform 10,000-Iteration Hot-Path Benchmark (Gen2 = 0) ---

    [Fact]
    public async Task PlatformHotPathBenchmark_TenThousandIterations_ZeroGen2_ReportsMetrics()
    {
        const int iterations = 10_000;
        const int prePopulatedAccounts = 1_000;

        // Setup 1: FailClosedEdgePermissionEvaluator with 1,000 accounts hydrated
        var evaluator = new FailClosedEdgePermissionEvaluator();
        var accountSnapshots = new List<AccountPermissionSnapshotItem>(prePopulatedAccounts);
        var revokedSnapshots = new List<RevokedTokenSnapshotItem>(prePopulatedAccounts);
        var disabledIds = new List<string>(100);
        DateTime futureUtc = DateTime.UtcNow.AddHours(1);

        for (int i = 0; i < prePopulatedAccounts; i++)
        {
            accountSnapshots.Add(new AccountPermissionSnapshotItem
            {
                AccountId = $"acc-{i}",
                PermissionVersion = 1,
                Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                {
                    ["account.info.manage"] = true
                }
            });
            revokedSnapshots.Add(new RevokedTokenSnapshotItem
            {
                SessionOrJwtId = $"sid-revoked-{i}",
                ExpiresUtc = futureUtc
            });
            if (i < 100)
                disabledIds.Add($"acc-disabled-{i}");
        }

        var snapshot = new EdgeAuthSnapshotModel
        {
            CatalogVersion = 1,
            SnapshotSequence = 1,
            GeneratedUtc = DateTime.UtcNow,
            PermissionOverrides = accountSnapshots,
            RevokedTokens = revokedSnapshots,
            DisabledAccountIds = disabledIds
        };

        await evaluator.ApplyPermissionSnapshotAsync(snapshot);

        var revocationCache = new InMemoryTokenRevocationCache();
        await revocationCache.ApplySnapshotAsync(snapshot);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubKey = new ECDsaSecurityKey(ECDsa.Create(ecdsa.ExportParameters(false))) { KeyId = "bench-kid-1" };
        using var jwksProvider = new JwksKeyProvider();
        jwksProvider.UpdateKeys([pubKey]);

        // Pre-allocate keys/arrays to avoid benchmark harness noise
        string[] accountKeys = Enumerable.Range(0, prePopulatedAccounts).Select(static i => $"acc-{i}").ToArray();
        string[] sessionKeys = Enumerable.Range(0, prePopulatedAccounts).Select(static i => $"sid-active-{i}").ToArray();

        // Warmup all 3 hot-paths
        for (int i = 0; i < 200; i++)
        {
            await evaluator.InvalidateAccountAsync(accountKeys[i % prePopulatedAccounts], newPermissionVersion: 2);
            _ = await revocationCache.IsRevokedAsync(sessionKeys[i % prePopulatedAccounts]);
            _ = await revocationCache.IsAccountDisabledAsync(accountKeys[i % prePopulatedAccounts]);
            _ = jwksProvider.HasCachedSigningKeys;
        }

        var evalMetrics = await MeasureHotPathAsync(
            "FailClosedEdgePermissionEvaluator.InvalidateAccountAsync (1k-acct overlay)",
            iterations,
            async i => await evaluator.InvalidateAccountAsync(
                accountKeys[i % prePopulatedAccounts],
                newPermissionVersion: (i / prePopulatedAccounts) + 3));

        var revMetrics = await MeasureHotPathAsync(
            "InMemoryTokenRevocationCache.IsRevoked+IsAccountDisabled (1k-entry)",
            iterations,
            async i =>
            {
                bool r = await revocationCache.IsRevokedAsync(sessionKeys[i % prePopulatedAccounts]);
                bool d = await revocationCache.IsAccountDisabledAsync(accountKeys[i % prePopulatedAccounts]);
                if (r || d) throw new InvalidOperationException("Unexpected revocation in benchmark");
            });

        var jwksMetrics = await MeasureHotPathAsync(
            "JwksKeyProvider.HasCachedSigningKeys",
            iterations,
            _ =>
            {
                if (!jwksProvider.HasCachedSigningKeys)
                    throw new InvalidOperationException("Expected cached signing keys");
                return ValueTask.CompletedTask;
            });

        foreach (HotPathMetrics m in new[] { evalMetrics, revMetrics, jwksMetrics })
        {
            string line =
                $"[PLATFORM-BENCH] {m.Name} | Ops={iterations} | Throughput={m.OpsPerSec:N0} ops/s | Mean={m.MeanMs:F6} ms | P95={m.P95Ms:F6} ms | Gen0={m.Gen0} Gen1={m.Gen1} Gen2={m.Gen2} | ThreadAlloc={m.ThreadAllocKb:F2} KB | ManagedDelta={m.ManagedDeltaKb:F2} KB";
            output.WriteLine(line);
            Console.WriteLine(line);

            Assert.Equal(0, m.Gen2);
            Assert.True(m.OpsPerSec > 10_000, $"Expected > 10,000 ops/s for {m.Name}, actual: {m.OpsPerSec:N0}");
        }

        // JwksKeyProvider.HasCachedSigningKeys must be strictly zero-allocation!
        Assert.Equal(0, jwksMetrics.Gen0);
        Assert.Equal(0, jwksMetrics.Gen1);
        Assert.Equal(0, jwksMetrics.Gen2);
        Assert.Equal(0.0, jwksMetrics.ThreadAllocKb);
    }

    private sealed record HotPathMetrics(
        string Name,
        double OpsPerSec,
        double MeanMs,
        double P95Ms,
        int Gen0,
        int Gen1,
        int Gen2,
        double ThreadAllocKb,
        double ManagedDeltaKb);

    private static async Task<HotPathMetrics> MeasureHotPathAsync(
        string name,
        int iterations,
        Func<int, ValueTask> action)
    {
        double[] latenciesMs = new double[iterations];
        double tickToMs = 1000.0 / Stopwatch.Frequency;

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);
        long memBefore = GC.GetTotalMemory(false);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        long totalStart = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            await action(i);
            long t1 = Stopwatch.GetTimestamp();
            latenciesMs[i] = (t1 - t0) * tickToMs;
        }
        long totalEnd = Stopwatch.GetTimestamp();

        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long memAfter = GC.GetTotalMemory(false);
        int g0After = GC.CollectionCount(0);
        int g1After = GC.CollectionCount(1);
        int g2After = GC.CollectionCount(2);

        Array.Sort(latenciesMs);
        double totalSeconds = (totalEnd - totalStart) / (double)Stopwatch.Frequency;
        double opsPerSec = iterations / Math.Max(totalSeconds, 1e-9);
        double meanMs = (totalSeconds * 1000.0) / iterations;
        double p95Ms = latenciesMs[(int)(iterations * 0.95)];

        return new HotPathMetrics(
            name,
            opsPerSec,
            meanMs,
            p95Ms,
            g0After - g0Before,
            g1After - g1Before,
            g2After - g2Before,
            (allocAfter - allocBefore) / 1024.0,
            (memAfter - memBefore) / 1024.0);
    }
}
