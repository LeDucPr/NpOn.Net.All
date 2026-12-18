using System.Diagnostics.Metrics;
using System.Net;
using System.Runtime.Serialization;
using System.ServiceModel;
using Common.Extensions.NpOn.CommonEnums;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Grpc.Options;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;

namespace NpOn.Integration.Tests;

/// <summary>
/// Full 3-Step Code-First gRPC Expand-and-Contract end-to-end HTTP/2 Kestrel integration tests:
/// <list type="number">
///   <item><description><b>Step 1 (Expand)</b>: Server exposes both deprecated <c>v1</c> and additive <c>v2</c>; legacy <c>v1</c> succeeds, receives deprecation headers/trailers, and emits <c>npon_grpc_operation_calls_total{contract.version="v1",contract.deprecated="true"}</c>.</description></item>
///   <item><description><b>Step 2 (Migrate)</b>: Callers migrate to <c>v2</c> with additive <c>[DataMember(Order = 3)]</c>; <c>v2</c> counter increments while <c>v1</c> delta remains 0 (zero-traffic gate).</description></item>
///   <item><description><b>Step 3 (Contract)</b>: Server removes <c>v1</c>; migrated <c>v2</c> continues with zero downtime while stale <c>v1</c> hits <see cref="StatusCode.Unimplemented"/> handled cleanly by <see cref="ResilientGrpcInterceptor"/>.</description></item>
/// </list>
/// </summary>
public sealed class GrpcExpandAndContractLifecycleTests
{
    private const string LifecycleServiceName = "npon.v3.test.ExpandAndContractLifecycle";

    static GrpcExpandAndContractLifecycleTests()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
    }

    [Fact]
    public async Task ExpandMigrateContract_FullThreeStepLifecycle_OverKestrelHttp2_EnforcesZeroTrafficGateAndCleanContractRemoval()
    {
        long v1DeprecatedCount = 0;
        long v2ActiveCount = 0;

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
            string? service = null;
            string? version = null;
            string? deprecated = null;

            for (int i = 0; i < tags.Length; i++)
            {
                switch (tags[i].Key)
                {
                    case "grpc.service":
                        service = tags[i].Value as string;
                        break;
                    case "contract.version":
                        version = tags[i].Value as string;
                        break;
                    case "contract.deprecated":
                        deprecated = tags[i].Value as string;
                        break;
                }
            }

            if (!string.Equals(service, LifecycleServiceName, StringComparison.Ordinal))
                return;

            if (string.Equals(version, "v1", StringComparison.Ordinal) &&
                string.Equals(deprecated, "true", StringComparison.Ordinal))
            {
                Interlocked.Add(ref v1DeprecatedCount, measurement);
            }
            else if (string.Equals(version, "v2", StringComparison.Ordinal) &&
                     string.Equals(deprecated, "false", StringComparison.Ordinal))
            {
                Interlocked.Add(ref v2ActiveCount, measurement);
            }
        });
        listener.Start();

        // =====================================================================
        // STEP 1 (EXPAND): Server hosts BOTH deprecated v1 and additive v2
        // =====================================================================
        await using WebApplication expandedServer = await StartKestrelGrpcServerAsync(app =>
        {
            app.MapGrpcService<ExpandedLifecycleServiceImpl>();
        });
        string expandedAddress = GetBoundAddress(expandedServer);

        using GrpcChannel expandedChannel = GrpcChannel.ForAddress(expandedAddress);
        var headerProbe = new HeaderCapturingClientInterceptor();

        ILifecycleExpandContract legacyV1Client = expandedChannel
            .Intercept(headerProbe)
            .CreateGrpcService<ILifecycleExpandContract>();

        CommonResponse<LifecycleV1Payload> v1Response = await legacyV1Client.ExecuteV1(new LifecycleV1Request
        {
            AccountKey = "acct-step1",
            Sequence = 10
        });

        Assert.NotNull(v1Response);
        Assert.True(v1Response.Status);
        Assert.NotNull(v1Response.Data);
        Assert.Equal("v1:acct-step1", v1Response.Data!.ResultCode);
        Assert.Equal(10, v1Response.Data.ProcessedSequence);

        // Non-breaking deprecation metadata delivered in headers & trailers
        Assert.NotNull(headerProbe.LastResponseHeaders);
        Assert.Equal("true", headerProbe.LastResponseHeaders!.GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));
        Assert.Equal("ExecuteV2", headerProbe.LastResponseHeaders.GetValue(GrpcContractVersionTelemetryInterceptor.SunsetReplacementHeaderName));
        Assert.Equal("true", headerProbe.LastResponseTrailers?.GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));
        Assert.Equal("ExecuteV2", headerProbe.LastResponseTrailers?.GetValue(GrpcContractVersionTelemetryInterceptor.SunsetReplacementHeaderName));

        // MeterListener observed v1 deprecated call == 1
        Assert.Equal(1L, Interlocked.Read(ref v1DeprecatedCount));
        Assert.Equal(0L, Interlocked.Read(ref v2ActiveCount));

        // =====================================================================
        // STEP 2 (MIGRATE): Client switches to v2 with additive Order = 3 field
        // =====================================================================
        long v1BeforeMigrate = Interlocked.Read(ref v1DeprecatedCount);
        ILifecycleExpandContract migratedV2Client = expandedChannel
            .Intercept(headerProbe)
            .CreateGrpcService<ILifecycleExpandContract>();

        for (int i = 1; i <= 2; i++)
        {
            CommonResponse<LifecycleV2Payload> v2Response = await migratedV2Client.ExecuteV2(new LifecycleV2Request
            {
                AccountKey = $"acct-step2-{i}",
                Sequence = 20 + i,
                RegionTag = "ap-southeast-1"
            });

            Assert.NotNull(v2Response);
            Assert.True(v2Response.Status);
            Assert.NotNull(v2Response.Data);
            Assert.Equal($"v2:acct-step2-{i}", v2Response.Data!.ResultCode);
            Assert.Equal(20 + i, v2Response.Data.ProcessedSequence);
            Assert.Equal("ap-southeast-1", v2Response.Data.RegionBadge);
            Assert.Null(headerProbe.LastResponseHeaders?.GetValue(GrpcContractVersionTelemetryInterceptor.DeprecatedOperationHeaderName));
        }

        // 0-traffic gate proven: v2 incremented while v1 delta stayed 0
        long v1DeltaDuringMigrate = Interlocked.Read(ref v1DeprecatedCount) - v1BeforeMigrate;
        Assert.Equal(0L, v1DeltaDuringMigrate);
        Assert.Equal(2L, Interlocked.Read(ref v2ActiveCount));

        // =====================================================================
        // STEP 3 (CONTRACT): Server removes v1 and hosts ONLY v2
        // =====================================================================
        await using WebApplication contractedV2Server = await StartKestrelGrpcServerAsync(app =>
        {
            app.MapGrpcService<ContractedV2OnlyLifecycleServiceImpl>();
        });
        string contractedAddress = GetBoundAddress(contractedV2Server);

        using GrpcChannel contractedChannel = GrpcChannel.ForAddress(contractedAddress);

        // 3a. Migrated v2 client continues with zero downtime
        ILifecycleContractedV2Contract v2OnlyClient = contractedChannel.CreateGrpcService<ILifecycleContractedV2Contract>();
        CommonResponse<LifecycleV2Payload> v2AfterContract = await v2OnlyClient.ExecuteV2(new LifecycleV2Request
        {
            AccountKey = "acct-step3",
            Sequence = 30,
            RegionTag = "ap-southeast-1"
        });

        Assert.NotNull(v2AfterContract);
        Assert.True(v2AfterContract.Status);
        Assert.Equal("ap-southeast-1", v2AfterContract.Data!.RegionBadge);
        Assert.Equal(3L, Interlocked.Read(ref v2ActiveCount));

        // 3b. Stale v1 caller hits StatusCode.Unimplemented -> ResilientGrpcInterceptor handles cleanly:
        // [GRPC CONTRACT MISMATCH] warning, 0 retries, 0 Saga Outbox buffering, non-null CommonResponse failure envelope.
        var resilientLogger = new CapturingLogger<ResilientGrpcInterceptor>();
        var attemptCounter = new AttemptCountingInterceptor();
        int outboxRecorded = 0;

        var resilientInterceptor = new ResilientGrpcInterceptor(
            resilientLogger,
            new ResilientGrpcClientOptions
            {
                AllowGracefulDegradation = true,
                DegradeOnContractMismatch = true,
                EnableSagaOutboxFallback = true,
                MaxRetries = 3,
                FallbackFactory = null,
                OnSagaOutboxRecorded = (_, _, _) => Interlocked.Increment(ref outboxRecorded)
            })
        {
            Host = contractedAddress
        };

        ILifecycleExpandContract staleV1Client = contractedChannel
            .Intercept(attemptCounter)
            .Intercept(resilientInterceptor)
            .CreateGrpcService<ILifecycleExpandContract>();

        CommonResponse<LifecycleV1Payload> staleV1Res = await staleV1Client.ExecuteV1(new LifecycleV1Request
        {
            AccountKey = "stale-v1",
            Sequence = 1
        });

        Assert.NotNull(staleV1Res);
        Assert.False(staleV1Res.Status);
        Assert.Equal(EErrorCode.GrpcUnimplemented, staleV1Res.ErrorCode);
        Assert.Equal(1, attemptCounter.Attempts); // Zero retries on StatusCode.Unimplemented
        Assert.Equal(0, outboxRecorded);          // Zero Saga Outbox buffering on contract mismatch
        Assert.Contains(resilientLogger.Entries, static e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("[GRPC CONTRACT MISMATCH]", StringComparison.Ordinal));
    }

    // =========================================================================
    // Kestrel Host & Test Contract Doubles
    // =========================================================================

    private static async Task<WebApplication> StartKestrelGrpcServerAsync(Action<WebApplication> mapEndpoints)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2));
        builder.Services
            .AddNpOnCodeFirstGrpc(o => o.EnableUnencrypted = true)
            .WithContractEvolutionTelemetry();

        WebApplication app = builder.Build();
        app.UseRouting();
        mapEndpoints(app);
        await app.StartAsync();
        return app;
    }

    private static string GetBoundAddress(WebApplication app) =>
        app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();

    [DataContract]
    public sealed record LifecycleV1Request
    {
        [DataMember(Order = 1)] public string AccountKey { get; set; } = string.Empty;
        [DataMember(Order = 2)] public int Sequence { get; set; }
    }

    [DataContract]
    public sealed record LifecycleV2Request
    {
        [DataMember(Order = 1)] public string AccountKey { get; set; } = string.Empty;
        [DataMember(Order = 2)] public int Sequence { get; set; }
        [DataMember(Order = 3)] public string RegionTag { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed record LifecycleV1Payload
    {
        [DataMember(Order = 1)] public string ResultCode { get; set; } = string.Empty;
        [DataMember(Order = 2)] public int ProcessedSequence { get; set; }
    }

    [DataContract]
    public sealed record LifecycleV2Payload
    {
        [DataMember(Order = 1)] public string ResultCode { get; set; } = string.Empty;
        [DataMember(Order = 2)] public int ProcessedSequence { get; set; }
        [DataMember(Order = 3)] public string RegionBadge { get; set; } = string.Empty;
    }

    [ServiceContract(Name = LifecycleServiceName)]
    public interface ILifecycleExpandContract
    {
        [OperationContract]
        [GrpcOperationVersion("v1", Deprecated = true, ReplacementOperation = "ExecuteV2")]
        Task<CommonResponse<LifecycleV1Payload>> ExecuteV1(LifecycleV1Request request);

        [OperationContract]
        [GrpcOperationVersion("v2")]
        Task<CommonResponse<LifecycleV2Payload>> ExecuteV2(LifecycleV2Request request);
    }

    [ServiceContract(Name = LifecycleServiceName)]
    public interface ILifecycleContractedV2Contract
    {
        [OperationContract]
        [GrpcOperationVersion("v2")]
        Task<CommonResponse<LifecycleV2Payload>> ExecuteV2(LifecycleV2Request request);
    }

    public sealed class ExpandedLifecycleServiceImpl : ILifecycleExpandContract
    {
        public Task<CommonResponse<LifecycleV1Payload>> ExecuteV1(LifecycleV1Request request)
        {
            var resp = new CommonResponse<LifecycleV1Payload>
            {
                Data = new LifecycleV1Payload
                {
                    ResultCode = $"v1:{request.AccountKey}",
                    ProcessedSequence = request.Sequence
                }
            };
            resp.SetSuccess();
            return Task.FromResult(resp);
        }

        public Task<CommonResponse<LifecycleV2Payload>> ExecuteV2(LifecycleV2Request request)
        {
            var resp = new CommonResponse<LifecycleV2Payload>
            {
                Data = new LifecycleV2Payload
                {
                    ResultCode = $"v2:{request.AccountKey}",
                    ProcessedSequence = request.Sequence,
                    RegionBadge = request.RegionTag
                }
            };
            resp.SetSuccess();
            return Task.FromResult(resp);
        }
    }

    public sealed class ContractedV2OnlyLifecycleServiceImpl : ILifecycleContractedV2Contract
    {
        public Task<CommonResponse<LifecycleV2Payload>> ExecuteV2(LifecycleV2Request request)
        {
            var resp = new CommonResponse<LifecycleV2Payload>
            {
                Data = new LifecycleV2Payload
                {
                    ResultCode = $"v2:{request.AccountKey}",
                    ProcessedSequence = request.Sequence,
                    RegionBadge = request.RegionTag
                }
            };
            resp.SetSuccess();
            return Task.FromResult(resp);
        }
    }

    private sealed class HeaderCapturingClientInterceptor : Interceptor
    {
        public Metadata? LastResponseHeaders { get; private set; }
        public Metadata? LastResponseTrailers { get; private set; }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            AsyncUnaryCall<TResponse> call = continuation(request, context);
            Task<TResponse> wrapped = AwaitCallAsync(call);
            return new AsyncUnaryCall<TResponse>(
                wrapped,
                call.ResponseHeadersAsync,
                call.GetStatus,
                call.GetTrailers,
                call.Dispose);
        }

        private async Task<TResponse> AwaitCallAsync<TResponse>(AsyncUnaryCall<TResponse> call)
        {
            LastResponseHeaders = await call.ResponseHeadersAsync.ConfigureAwait(false);
            TResponse response = await call.ResponseAsync.ConfigureAwait(false);
            LastResponseTrailers = call.GetTrailers();
            return response;
        }
    }

    private sealed class AttemptCountingInterceptor : Interceptor
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            Interlocked.Increment(ref _attempts);
            return continuation(request, context);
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
