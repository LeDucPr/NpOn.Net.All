using System.ServiceModel;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Grpc.Net.ClientFactory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Hosting.AspNetCore.Options;
using NpOn.Observability.Tracker;
using NpOn.Observability.Tracker.Options;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf;
using ProtoBuf.Meta;

namespace NpOn.Platform.Tests;

public sealed class DiContainerValidationRegressionTests
{
    private sealed class TestGrpcWorkerProgram(string[] args) : GrpcWorkerProgram(args)
    {
        protected override Task ConfigureServices(IServiceCollection services) => Task.CompletedTask;
        protected override Task ConfigurePipeline(WebApplication app) => Task.CompletedTask;
    }

    private sealed class TestHttpEdgeProgram(string[] args) : HttpEdgeProgram(args);

    [Fact]
    public async Task GrpcWorkerProgram_SlimBuilder_PassesValidateScopesAndValidateOnBuild_WithoutMvcServices()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"npon-slim-worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.yaml"), """
                App:
                  Name: TrackerService
                  IsDevEnvironment: true
                Host:
                  Domain: "http://127.0.0.1"
                  Port: 0
                Grpc:
                  StandardMode: true
                """);

            var program = new TestGrpcWorkerProgram(["--contentRoot", tempDir]);
            await using WebApplication app = program.Build();

            Assert.NotNull(app.Services.GetRequiredService<IOptions<NpOnGrpcOptions>>().Value);
            Assert.NotNull(app.Services.GetRequiredService<IOptions<HostingOptions>>().Value);
            Assert.NotNull(app.Services.GetRequiredService<IInterServiceTokenService>());
            Assert.Null(app.Services.GetService<IActionDescriptorCollectionProvider>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task HttpEdgeProgram_PassesValidateScopesAndValidateOnBuild_WithEdgeSecurityServices()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"npon-edge-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "appsettings.yaml"), """
                App:
                  Name: SSO
                  IsDevEnvironment: true
                Host:
                  Domain: "http://127.0.0.1"
                  Port: 0
                Grpc:
                  StandardMode: false
                """);

            var program = new TestHttpEdgeProgram(["--contentRoot", tempDir]);
            await using WebApplication app = program.Build();

            Assert.NotNull(app.Services.GetRequiredService<ITokenRevocationCache>());
            Assert.NotNull(app.Services.GetRequiredService<IEdgePermissionEvaluator>());
            Assert.NotNull(app.Services.GetRequiredService<IJwksKeyProvider>());
            Assert.NotNull(app.Services.GetRequiredService<IActionDescriptorCollectionProvider>());

            using IServiceScope scope = app.Services.CreateScope();
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ContextService>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PlatformOptions_ValidateDataAnnotationsAndValidateOnStart_FailsFastOnInvalidAndSucceedsOnValid()
    {
        // Invalid NpOnGrpcOptions (DnsRefreshSeconds = 0 violates [Range(1, 86400)])
        var badGrpcServices = new ServiceCollection();
        badGrpcServices.AddNpOnGrpc(opt => opt.DnsRefreshSeconds = 0);
        using ServiceProvider badGrpcSp = badGrpcServices.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() =>
            badGrpcSp.GetRequiredService<IOptions<NpOnGrpcOptions>>().Value);

        // Invalid EdgeSecurityOptions (Issuer = "" violates [Required])
        IConfiguration badEdgeCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EdgeSecurity:Issuer"] = "",
                ["EdgeSecurity:Audience"] = "npon-api"
            })
            .Build();
        var badEdgeCfgServices = new ServiceCollection();
        badEdgeCfgServices.AddNpOnEdgeSecurity(badEdgeCfg);
        using ServiceProvider badEdgeSp = badEdgeCfgServices.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() =>
            badEdgeSp.GetRequiredService<IOptions<EdgeSecurityOptions>>().Value);

        // Invalid TrackerPipelineOptions (ServiceName = "" violates [Required])
        var badTrackerServices = new ServiceCollection();
        badTrackerServices.AddNpOnTracker(opt => opt.ServiceName = "");
        using ServiceProvider badTrackerSp = badTrackerServices.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() =>
            badTrackerSp.GetRequiredService<IOptions<TrackerPipelineOptions>>().Value);

        // Valid combined Platform options pass ValidateScopes + ValidateOnBuild
        var validServices = new ServiceCollection();
        validServices.AddNpOnGrpc(opt => opt.DnsRefreshSeconds = 30);
        validServices.AddNpOnEdgeSecurity();
        validServices.AddNpOnTracker(opt => opt.ServiceName = "ValidService");
        using ServiceProvider validSp = validServices.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        Assert.Equal(30, validSp.GetRequiredService<IOptions<NpOnGrpcOptions>>().Value.DnsRefreshSeconds);
        Assert.Equal("ValidService", validSp.GetRequiredService<IOptions<TrackerPipelineOptions>>().Value.ServiceName);
    }

    [Fact]
    public void PermissionControllerAttribute_StringCodeOverload_CompilesUnambiguouslyAndChecksCodes()
    {
        var codeOnlyAttr = new PermissionControllerAttribute("USER_READ");
        Assert.Equal(0L, codeOnlyAttr.PermissionMask);
        Assert.False(codeOnlyAttr.IsHasPermission(1L, "USER_READ"));

        var codeWithMaskAttr = new PermissionControllerAttribute("USER_READ", 1L | 2L);
        Assert.Equal(3L, codeWithMaskAttr.PermissionMask);
        Assert.True(codeWithMaskAttr.IsHasPermission(1L, "USER_READ"));
        Assert.False(codeWithMaskAttr.IsHasPermission(1L, "ADMIN_WRITE"));
        Assert.False(codeWithMaskAttr.IsHasPermission(0L, "USER_READ"));
    }

    [Fact]
    public void PermissionRequiredAttribute_NonZeroMask_DeniesZeroPermissionMask()
    {
        var restricted = new PermissionRequiredAttribute("Manage", 2L);
        Assert.False(restricted.IsHasPermission(0L));
        Assert.True(restricted.IsHasPermission(2L));
        Assert.False(restricted.IsHasPermission(1L));

        var unrestricted = new PermissionRequiredAttribute("Open");
        Assert.True(unrestricted.IsHasPermission(0L));
        Assert.True(unrestricted.IsHasPermission(2L));
    }

    [Fact]
    public void GrpcQuery_CommonQuery_CommonAbsQuery_And_CommonResponse_RoundTripThroughProtobufNetDeepClone()
    {
        DateTime utcNow = new(2026, 12, 11, 19, 30, 0, DateTimeKind.Utc);
        GrpcQuery common = new CommonQuery
        {
            Status = true,
            ErrorCode = EErrorCode.NoErrorCode,
            Object = "payload-1",
            QueryUtcTime = utcNow
        };

        var clonedCommon = Assert.IsType<CommonQuery>(Serializer.DeepClone(common));
        Assert.True(clonedCommon.Status);
        Assert.Equal(EErrorCode.NoErrorCode, clonedCommon.ErrorCode);
        Assert.Equal("payload-1", clonedCommon.Object);
        Assert.Equal(utcNow, clonedCommon.QueryUtcTime);

        var isolatedModel = RuntimeTypeModel.Create();
        isolatedModel.Add(typeof(GrpcQuery), applyDefaultBehaviour: true);
        isolatedModel.Add(typeof(CommonAbsQuery), applyDefaultBehaviour: true)
            .AddSubType(150, typeof(RegressionAbsQuery));
        isolatedModel.Add(typeof(RegressionAbsQuery), applyDefaultBehaviour: true);

        GrpcQuery abs = new RegressionAbsQuery
        {
            Status = true,
            ErrorCode = EErrorCode.NoErrorCode,
            Object = "abs-payload",
            QueryUtcTime = utcNow,
            CorrelationTag = "corr-42"
        };

        var clonedAbs = Assert.IsType<RegressionAbsQuery>(isolatedModel.DeepClone(abs));
        Assert.True(clonedAbs.Status);
        Assert.Equal("abs-payload", clonedAbs.Object);
        Assert.Equal("corr-42", clonedAbs.CorrelationTag);
        Assert.Equal(utcNow, clonedAbs.QueryUtcTime);

        var baseResp = new CommonResponse { Version = 3, TotalRow = 2 };
        baseResp.SetSuccess();
        var clonedBaseResp = Serializer.DeepClone(baseResp);
        Assert.True(clonedBaseResp.Status);
        Assert.Equal(3, clonedBaseResp.Version);
        Assert.Equal(2, clonedBaseResp.TotalRow);

        var typedResp = new CommonResponse<string>
        {
            Data = "ok-v3",
            Version = 3,
            TotalRow = 1
        };
        typedResp.SetSuccess();
        var clonedResp = Serializer.DeepClone(typedResp);
        Assert.True(clonedResp.Status);
        Assert.Equal("ok-v3", clonedResp.Data);
        Assert.Equal(3, clonedResp.Version);
        Assert.Equal(1, clonedResp.TotalRow);
    }

    [Fact]
    public void LoggerMode_AddNpOnLogging_DoesNotMutateGlobalStaticLogLogger()
    {
        Serilog.ILogger previous = Serilog.Log.Logger;
        Serilog.ILogger sentinel = new Serilog.LoggerConfiguration().CreateLogger();
        Serilog.Log.Logger = sentinel;
        try
        {
            var services = new ServiceCollection();
            services.AddNpOnLogging();

            Assert.True(ReferenceEquals(sentinel, Serilog.Log.Logger));

            using var sp = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            Assert.True(ReferenceEquals(sentinel, Serilog.Log.Logger));
            Assert.NotNull(sp.GetRequiredService<ILogger<DiContainerValidationRegressionTests>>());
        }
        finally
        {
            Serilog.Log.Logger = previous;
            (sentinel as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void SharedGrpcClientResolver_AddConnectService_PreservesExplicitUrl()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddHttpContextAccessor();
        services.AddNpOnGrpc();
        services.AddScoped(_ => new GrpcHeaderConfig(
            EGrpcEndUseType.InternalServer,
            null,
            null,
            "NpOn.Test"));

        services.AddConnectService(
            new ActionGrpcClientResolver((s, resolvedUrl) =>
                s.RegisterGrpcClientLoadBalancing<IExplicitUrlProbeGrpcClient>(resolvedUrl)),
            url: "http://127.0.0.1:45123");

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var optionsMonitor = sp.GetRequiredService<IOptionsMonitor<GrpcClientFactoryOptions>>();
        GrpcClientFactoryOptions clientOptions = optionsMonitor.Get(nameof(IExplicitUrlProbeGrpcClient));
        Assert.NotNull(clientOptions.Address);
        Assert.Equal("127.0.0.1", clientOptions.Address!.Host);
        Assert.Equal(45123, clientOptions.Address.Port);
    }

    [ServiceContract]
    public interface IExplicitUrlProbeGrpcClient
    {
        [OperationContract]
        Task<CommonResponse<bool>> Ping();
    }

    [ProtoContract]
    public sealed record RegressionAbsQuery : CommonAbsQuery
    {
        [ProtoMember(1)] public override bool Status { get; set; }
        [ProtoMember(2)] public override EErrorCode? ErrorCode { get; set; }
        [ProtoMember(3)] public override string? Object { get; set; }
        [ProtoMember(4)] public override DateTime QueryUtcTime { get; set; }
        [ProtoMember(5)] public string? CorrelationTag { get; set; }
    }
}
