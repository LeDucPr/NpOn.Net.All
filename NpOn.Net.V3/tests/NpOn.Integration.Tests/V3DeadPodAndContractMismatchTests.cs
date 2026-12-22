using System.Net;
using System.Runtime.Serialization;
using System.ServiceModel;
using Common.Extensions.NpOn.CommonEnums;
using Controllers.NpOn.SSO.Controllers;
using Controllers.NpOn.SSO.OutputModels;
using Controllers.NpOn.SSO.Requests;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Grpc.Options;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using NpOn.Hosting.AspNetCore.Controllers;

namespace NpOn.Integration.Tests;

/// <summary>
/// Wave-2 end-to-end integration tests over real HTTP/2 Kestrel proving exact behavior when:
/// 1. A <c>v1</c> downstream pod is dead/absent (<see cref="StatusCode.Unavailable"/>),
/// 2. A <c>v1</c> pod is replaced by a <c>v2</c> service removing/renaming RPCs (<see cref="StatusCode.Unimplemented"/>),
/// 3. A <c>v2</c> service breaks protobuf wire compatibility by reusing <c>[DataMember(Order = N)]</c> with an incompatible wire type (<c>ProtoException</c>),
/// 4. A <c>v2</c> service performs safe additive <c>[DataMember(Order = N)]</c> evolution (zero-downtime rolling upgrade).
/// </summary>
public sealed class V3DeadPodAndContractMismatchTests
{
    static V3DeadPodAndContractMismatchTests()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
    }

    // =========================================================================
    // Test 1: Dead v1 Pod (StatusCode.Unavailable) through NpOn.SSO Gateway
    // =========================================================================

    [Fact]
    public async Task DeadV1Pod_Unavailable_ThroughSsoAccountController_MapsToGrpcUnavailableAndSetsHeader()
    {
        string deadAddress = await AllocateStoppedHttp2AddressAsync();
        using GrpcChannel channel = GrpcChannel.ForAddress(deadAddress);
        IAuthenticationService deadAuthClient = channel.CreateGrpcService<IAuthenticationService>();

        (AccountController controller, DefaultHttpContext httpCtx, JwksKeyProvider jwks) = CreateSsoAccountController(deadAuthClient);
        using var jwksScope = jwks;

        CommonApiResponse<AccountLoginResponseWrapper> apiResponse = await controller.Login(new AccountLoginRequest
        {
            UserName = "alice",
            Password = "Password@123",
            AuthType = EAuthentication.WebApp
        });

        Assert.NotNull(apiResponse);
        Assert.False(apiResponse.Status);
        Assert.Equal(EErrorCode.GrpcUnavailable, apiResponse.ErrorCode);
        Assert.Equal(
            nameof(StatusCode.Unavailable),
            httpCtx.Response.Headers[CommonController.UpstreamGrpcStatusHeaderName].ToString());
    }

    // =========================================================================
    // Test 2: Dead v1 Pod + ResilientGrpcInterceptor (Null-Safe Degradation + Outbox Fallback)
    // =========================================================================

    [Fact]
    public async Task DeadV1Pod_Unavailable_ThroughResilientGrpcInterceptor_SynthesizesNonNullResponseAndRecordsOutbox()
    {
        string deadAddress = await AllocateStoppedHttp2AddressAsync();
        int outboxRecordCount = 0;
        string? recordedMethod = null;

        var resilientOptions = new ResilientGrpcClientOptions
        {
            AllowGracefulDegradation = true,
            EnableSagaOutboxFallback = true,
            FallbackFactory = null, // Exercises null-safe CommonResponse<T> synthesis (no NRE)
            OnSagaOutboxRecorded = (_, method, _) =>
            {
                outboxRecordCount++;
                recordedMethod = method;
            }
        };
        var interceptor = new ResilientGrpcInterceptor(
            NullLogger<ResilientGrpcInterceptor>.Instance,
            resilientOptions)
        {
            Host = deadAddress
        };

        using GrpcChannel channel = GrpcChannel.ForAddress(deadAddress);
        IAuthenticationService resilientAuthClient = channel
            .Intercept(interceptor)
            .CreateGrpcService<IAuthenticationService>();

        CommonResponse<AccountLoginRModel> directRes = await resilientAuthClient.Login(new AccountLoginQuery
        {
            UserName = "bob",
            Password = "Password@123",
            AuthType = EAuthentication.WebApp
        });

        Assert.NotNull(directRes);
        Assert.False(directRes.Status);
        Assert.Equal(EErrorCode.GrpcUnavailable, directRes.ErrorCode);
        Assert.Equal(1, outboxRecordCount);
        Assert.Contains("Login", recordedMethod, StringComparison.OrdinalIgnoreCase);

        // Calling through NpOn.SSO AccountController must ALSO succeed cleanly without NullReferenceException
        (AccountController controller, _, JwksKeyProvider jwks) = CreateSsoAccountController(resilientAuthClient);
        using var jwksScope = jwks;
        CommonApiResponse<AccountLoginResponseWrapper> gatewayRes = await controller.Login(new AccountLoginRequest
        {
            UserName = "bob",
            Password = "Password@123",
            AuthType = EAuthentication.WebApp
        });

        Assert.NotNull(gatewayRes);
        Assert.False(gatewayRes.Status);
        Assert.Equal(2, outboxRecordCount);
    }

    // =========================================================================
    // Test 3: v1 Pod Replaced by Incompatible v2 Service (StatusCode.Unimplemented)
    // =========================================================================

    [Fact]
    public async Task ChangedGrpcContract_V1ReplacedByV2_Unimplemented_ThroughSsoAndResilientInterceptor_NeverBuffersOutbox()
    {
        await using WebApplication v2Server = await StartKestrelGrpcServerAsync(app =>
        {
            // Server hosts ONLY V2OnlyService — IAuthenticationService is NOT mapped (simulates removed/renamed v1 RPCs)
            app.MapGrpcService<V2OnlyServiceImpl>();
        });

        string address = GetBoundAddress(v2Server);
        using GrpcChannel channel = GrpcChannel.ForAddress(address);

        // 3a. Direct call through NpOn.SSO AccountController -> maps to GrpcUnimplemented + X-Upstream-Grpc-Status header
        IAuthenticationService directAuthClient = channel.CreateGrpcService<IAuthenticationService>();
        (AccountController controller, DefaultHttpContext httpCtx, JwksKeyProvider jwks) = CreateSsoAccountController(directAuthClient);
        using var jwksScope = jwks;

        CommonApiResponse<AccountLoginResponseWrapper> ssoResponse = await controller.Login(new AccountLoginRequest
        {
            UserName = "carol",
            Password = "Password@123",
            AuthType = EAuthentication.WebApp
        });

        Assert.NotNull(ssoResponse);
        Assert.False(ssoResponse.Status);
        Assert.Equal(EErrorCode.GrpcUnimplemented, ssoResponse.ErrorCode);
        Assert.Equal(
            nameof(StatusCode.Unimplemented),
            httpCtx.Response.Headers[CommonController.UpstreamGrpcStatusHeaderName].ToString());

        // 3b. Call through ResilientGrpcInterceptor (DegradeOnContractMismatch = true) -> non-null failed CommonResponse, ZERO outbox buffer!
        int outboxRecorded = 0;
        var degradeInterceptor = new ResilientGrpcInterceptor(
            NullLogger<ResilientGrpcInterceptor>.Instance,
            new ResilientGrpcClientOptions
            {
                AllowGracefulDegradation = true,
                DegradeOnContractMismatch = true,
                EnableSagaOutboxFallback = true,
                FallbackFactory = null,
                OnSagaOutboxRecorded = (_, _, _) => outboxRecorded++
            })
        {
            Host = address
        };

        IAuthenticationService resilientAuthClient = channel
            .Intercept(degradeInterceptor)
            .CreateGrpcService<IAuthenticationService>();

        CommonResponse<AccountLoginRModel> degradedRes = await resilientAuthClient.Login(new AccountLoginQuery
        {
            UserName = "carol",
            Password = "Password@123",
            AuthType = EAuthentication.WebApp
        });

        Assert.NotNull(degradedRes);
        Assert.False(degradedRes.Status);
        Assert.Equal(EErrorCode.GrpcUnimplemented, degradedRes.ErrorCode);
        Assert.Equal(0, outboxRecorded);

        // 3c. Call through ResilientGrpcInterceptor (DegradeOnContractMismatch = false) -> rethrows RpcException(Unimplemented) immediately!
        var strictInterceptor = new ResilientGrpcInterceptor(
            NullLogger<ResilientGrpcInterceptor>.Instance,
            new ResilientGrpcClientOptions
            {
                AllowGracefulDegradation = true,
                DegradeOnContractMismatch = false,
                EnableSagaOutboxFallback = true,
                OnSagaOutboxRecorded = (_, _, _) => outboxRecorded++
            })
        {
            Host = address
        };

        IAuthenticationService strictAuthClient = channel
            .Intercept(strictInterceptor)
            .CreateGrpcService<IAuthenticationService>();

        RpcException ex = await Assert.ThrowsAsync<RpcException>(() => strictAuthClient.Login(new AccountLoginQuery
        {
            UserName = "carol",
            Password = "Password@123",
            AuthType = EAuthentication.WebApp
        }));
        Assert.Equal(StatusCode.Unimplemented, ex.StatusCode);
        Assert.Equal(0, outboxRecorded);
    }

    // =========================================================================
    // Test 4: Wire-Type Breaking vs Safe Additive [DataMember(Order = N)] Evolution
    // =========================================================================

    [Fact]
    public async Task ChangedGrpcContract_WireTypeBreakingEvolution_HandledAsContractMismatch_WhileAdditiveEvolutionSucceeds()
    {
        // 4a. Breaking evolution: v2 server reuses [DataMember(Order = 1)] with an incompatible wire type (int Varint vs string LengthDelimited).
        await using WebApplication breakingV2Server = await StartKestrelGrpcServerAsync(app =>
        {
            app.MapGrpcService<BreakingV2ProfileServiceImpl>();
        });

        string breakingAddress = GetBoundAddress(breakingV2Server);
        using GrpcChannel breakingChannel = GrpcChannel.ForAddress(breakingAddress);

        int outboxRecorded = 0;
        var interceptor = new ResilientGrpcInterceptor(
            NullLogger<ResilientGrpcInterceptor>.Instance,
            new ResilientGrpcClientOptions
            {
                AllowGracefulDegradation = true,
                DegradeOnContractMismatch = true,
                EnableSagaOutboxFallback = true,
                FallbackFactory = null,
                OnSagaOutboxRecorded = (_, _, _) => outboxRecorded++
            })
        {
            Host = breakingAddress
        };

        IV1ProfileClientContract v1ClientAgainstBreakingV2 = breakingChannel
            .Intercept(interceptor)
            .CreateGrpcService<IV1ProfileClientContract>();

        // Real Kestrel HTTP/2 returns V2 wire payload (Order=1 as Varint); V1 client expects String (wire-type mismatch -> ProtoException / Internal)
        CommonResponse<V1ProfilePayload> breakingRes = await v1ClientAgainstBreakingV2.GetProfile(
            new V1ProfileRequest { AccountKey = "acct-1" });

        Assert.NotNull(breakingRes);
        Assert.False(breakingRes.Status);
        Assert.Equal(0, outboxRecorded); // Contract wire mismatch must NOT be buffered into Saga Outbox

        // Also verify direct call without ResilientGrpcInterceptor throws wire-deserialization failure and CommonController maps it cleanly
        IV1ProfileClientContract rawBreakingClient = breakingChannel.CreateGrpcService<IV1ProfileClientContract>();
        var probeHttpCtx = new DefaultHttpContext();
        var probeEdgeOpts = Options.Create(new EdgeSecurityOptions
        {
            Issuer = "https://sso.test.local",
            Audience = "npon-api",
            FailClosedOnStoreOutage = false
        });
        using var probeJwks = new JwksKeyProvider(null, new DummyHttpClientFactory(), NullLogger<JwksKeyProvider>.Instance);
        var probeContextSvc = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = probeHttpCtx },
            probeJwks,
            probeEdgeOpts);
        var probeController = new ProfileEvolutionProbeController(
            NullLogger<ProfileEvolutionProbeController>.Instance,
            probeContextSvc,
            rawBreakingClient)
        {
            ControllerContext = new ControllerContext { HttpContext = probeHttpCtx }
        };

        CommonApiResponse<V1ProfilePayload> gatewayBreakingRes = await probeController.GetProfile("acct-1");
        Assert.NotNull(gatewayBreakingRes);
        Assert.False(gatewayBreakingRes.Status);
        Assert.Equal(EErrorCode.GrpcInternal, gatewayBreakingRes.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(
            probeHttpCtx.Response.Headers[CommonController.UpstreamGrpcStatusHeaderName].ToString()));

        // 4b. Safe additive evolution: v2 server preserves Order=1 (string) & Order=2 (int), adds Order=3 (string).
        await using WebApplication additiveV2Server = await StartKestrelGrpcServerAsync(app =>
        {
            app.MapGrpcService<AdditiveV2ProfileServiceImpl>();
        });

        string additiveAddress = GetBoundAddress(additiveV2Server);
        using GrpcChannel additiveChannel = GrpcChannel.ForAddress(additiveAddress);

        IV1ProfileClientContract v1ClientAgainstAdditiveV2 = additiveChannel
            .Intercept(interceptor)
            .CreateGrpcService<IV1ProfileClientContract>();

        CommonResponse<V1ProfilePayload> additiveRes = await v1ClientAgainstAdditiveV2.GetProfile(
            new V1ProfileRequest { AccountKey = "acct-1" });

        Assert.NotNull(additiveRes);
        Assert.True(additiveRes.Status);
        Assert.NotNull(additiveRes.Data);
        Assert.Equal("acct-1", additiveRes.Data!.DisplayName);
        Assert.Equal(7, additiveRes.Data.TierLevel);
    }

    // =========================================================================
    // Test Helpers & Code-First Contract Doubles
    // =========================================================================

    private static async Task<string> AllocateStoppedHttp2AddressAsync()
    {
        await using WebApplication ephemeral = await StartKestrelGrpcServerAsync(_ => { });
        string address = GetBoundAddress(ephemeral);
        await ephemeral.StopAsync();
        return address;
    }

    private static async Task<WebApplication> StartKestrelGrpcServerAsync(Action<WebApplication> mapEndpoints)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2));
        builder.Services.AddNpOnGrpc(o => o.EnableUnencrypted = true);

        WebApplication app = builder.Build();
        app.UseRouting();
        mapEndpoints(app);
        await app.StartAsync();
        return app;
    }

    private static string GetBoundAddress(WebApplication app) =>
        app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();

    private static (AccountController Controller, DefaultHttpContext HttpContext, JwksKeyProvider Jwks) CreateSsoAccountController(
        IAuthenticationService authenticationService)
    {
        var httpCtx = new DefaultHttpContext();
        var edgeOpts = Options.Create(new EdgeSecurityOptions
        {
            Issuer = "https://sso.test.local",
            Audience = "npon-api",
            FailClosedOnStoreOutage = false
        });
        var jwks = new JwksKeyProvider(null, new DummyHttpClientFactory(), NullLogger<JwksKeyProvider>.Instance);
        var contextService = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = httpCtx },
            jwks,
            edgeOpts);

        var controller = new AccountController(
            NullLogger<AccountController>.Instance,
            contextService,
            authenticationService,
            new NoOpAccountPermissionService(),
            new InMemoryTokenRevocationCache(edgeOpts),
            edgeOpts)
        {
            ControllerContext = new ControllerContext { HttpContext = httpCtx }
        };

        return (controller, httpCtx, jwks);
    }

    private sealed class ProfileEvolutionProbeController(
        Microsoft.Extensions.Logging.ILogger<ProfileEvolutionProbeController> logger,
        ContextService contextService,
        IV1ProfileClientContract profileClient) : CommonController(logger, contextService)
    {
        public Task<CommonApiResponse<V1ProfilePayload>> GetProfile(string accountKey) =>
            ProcessRequest<V1ProfilePayload>(async response =>
            {
                CommonResponse<V1ProfilePayload> res = await profileClient
                    .GetProfile(new V1ProfileRequest { AccountKey = accountKey })
                    .ConfigureAwait(false);
                if (!res.Status)
                {
                    response.SetFail(res.ErrorMessages);
                    return;
                }

                response.Data = res.Data;
                response.SetSuccess();
            });
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class NoOpAccountPermissionService : IAccountPermissionService
    {
        public Task<CommonResponse<AccountPermissionExceptionRModel[]?>> AccountPermissionExceptionQuickGetByAccountId(
            AccountPermissionExceptionGetByAccountIdQuery exceptionGetByAccountIdQuery) =>
            throw new NotImplementedException();
        public Task<CommonResponse<bool>> SyncPermissionWithController(
            AccountPermissionControllerAddOrChangeCommand[] command) =>
            throw new NotImplementedException();
        public Task<CommonResponse<bool>> ClearOldControllersVersion(
            AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand command) =>
            throw new NotImplementedException();
        public Task<CommonResponse<bool>> AddOrChangeAccountPermissionException(
            AccountPermissionExceptionAddOrChangeCommand[] commands) =>
            throw new NotImplementedException();
        public Task<CommonResponse<bool>> AddOrChangeManyAccountPermissionException(
            AccountPermissionExceptionAddOrChangeManyCommand command) =>
            throw new NotImplementedException();
    }

    // --- V2-Only service (no IAuthenticationService) ---

    [ServiceContract(Name = "NpOn.Test.V2OnlyService")]
    public interface IV2OnlyService
    {
        [OperationContract]
        Task<CommonResponse<string>> PingV2();
    }

    public sealed class V2OnlyServiceImpl : IV2OnlyService
    {
        public Task<CommonResponse<string>> PingV2()
        {
            var res = new CommonResponse<string> { Data = "v2-ok" };
            res.SetSuccess();
            return Task.FromResult(res);
        }
    }

    // --- Wire-compatible vs Wire-breaking Code-First contracts sharing the exact same gRPC service name ---

    [DataContract]
    public sealed record V1ProfileRequest
    {
        [DataMember(Order = 1)] public string AccountKey { get; set; } = string.Empty;
    }

    [DataContract]
    public sealed record V1ProfilePayload
    {
        [DataMember(Order = 1)] public string DisplayName { get; set; } = string.Empty;
        [DataMember(Order = 2)] public int TierLevel { get; set; }
    }

    [DataContract]
    public sealed record BreakingV2ProfilePayload
    {
        // BREAKING CHANGE: Reuses Order = 1 with int (Varint) instead of string (LengthDelimited)!
        [DataMember(Order = 1)] public int BreakingNumericField { get; set; }
        [DataMember(Order = 2)] public int TierLevel { get; set; }
    }

    [DataContract]
    public sealed record AdditiveV2ProfilePayload
    {
        // SAFE ADDITIVE CHANGE: Preserves Order = 1 & Order = 2, appends Order = 3.
        [DataMember(Order = 1)] public string DisplayName { get; set; } = string.Empty;
        [DataMember(Order = 2)] public int TierLevel { get; set; }
        [DataMember(Order = 3)] public string RegionBadge { get; set; } = string.Empty;
    }

    [ServiceContract(Name = "NpOn.Test.ProfileEvolution")]
    public interface IV1ProfileClientContract
    {
        [OperationContract]
        Task<CommonResponse<V1ProfilePayload>> GetProfile(V1ProfileRequest request);
    }

    [ServiceContract(Name = "NpOn.Test.ProfileEvolution")]
    public interface IBreakingV2ProfileServerContract
    {
        [OperationContract]
        Task<CommonResponse<BreakingV2ProfilePayload>> GetProfile(V1ProfileRequest request);
    }

    [ServiceContract(Name = "NpOn.Test.ProfileEvolution")]
    public interface IAdditiveV2ProfileServerContract
    {
        [OperationContract]
        Task<CommonResponse<AdditiveV2ProfilePayload>> GetProfile(V1ProfileRequest request);
    }

    public sealed class BreakingV2ProfileServiceImpl : IBreakingV2ProfileServerContract
    {
        public Task<CommonResponse<BreakingV2ProfilePayload>> GetProfile(V1ProfileRequest request)
        {
            var res = new CommonResponse<BreakingV2ProfilePayload>
            {
                Data = new BreakingV2ProfilePayload { BreakingNumericField = 424242, TierLevel = 9 }
            };
            res.SetSuccess();
            return Task.FromResult(res);
        }
    }

    public sealed class AdditiveV2ProfileServiceImpl : IAdditiveV2ProfileServerContract
    {
        public Task<CommonResponse<AdditiveV2ProfilePayload>> GetProfile(V1ProfileRequest request)
        {
            var res = new CommonResponse<AdditiveV2ProfilePayload>
            {
                Data = new AdditiveV2ProfilePayload
                {
                    DisplayName = request.AccountKey,
                    TierLevel = 7,
                    RegionBadge = "ap-southeast-1"
                }
            };
            res.SetSuccess();
            return Task.FromResult(res);
        }
    }
}
