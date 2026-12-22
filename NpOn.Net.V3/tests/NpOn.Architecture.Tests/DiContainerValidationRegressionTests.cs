using System.ServiceModel;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Controllers.NpOn.SSO.Security;
using Grpc.Net.ClientFactory;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using MicroServices.Tracker.StorageAdapter.NpOn.TrackerStorageAdapter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Hosting.AspNetCore;
using NpOn.LocalQueryCatalog;
using NpOn.Observability.Tracker;
using NpOn.Security.EdgeSync;
using NpOn.Security.EdgeSync.Services;
using NpOn.Security.Grpc;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf;
using ProtoBuf.Meta;
using NpOn.Hosting.AspNetCore.Health;
using AccountHostingApp = MicroServices.Account.Service.NpOn.AccountService.Services.HostingApp;
using TrackerHostingApp = MicroServices.Tracker.Service.NpOn.TrackerService.Services.HostingApp;

namespace NpOn.Architecture.Tests;

public sealed class DiContainerValidationRegressionTests
{
    [Fact]
    public async Task TrackerHostingApp_WithoutClickHouseOrRedis_PassesValidateOnBuildAndStartsCleanly()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddHostedService<TrackerHostingApp>();

        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var hosted = Assert.Single(sp.GetServices<IHostedService>());
        Assert.IsType<TrackerHostingApp>(hosted);

        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SsoEdgeSecurity_And_EdgeAuthSyncHostedService_PassesValidateScopesAndValidateOnBuild()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EdgeSecurity:JwksUri"] = "http://127.0.0.1:40104/.well-known/jwks.json",
                ["EdgeSecurity:FailClosedOnStoreOutage"] = "true"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(config);
        services.AddNpOnGrpc();
        services.AddSingleton<IInterServiceTokenService>(new InterServiceTokenService(
            "NpOn-Regression-InterService-Secret-Key-At-Least-32-Chars!",
            TimeSpan.FromHours(1),
            TimeSpan.FromHours(2)));
        services.AddScoped<GrpcHeaderConfig>(_ => new GrpcHeaderConfig(
            EGrpcEndUseType.InternalServer,
            null,
            null,
            "NpOn.SSO"));

        services.AddNpOnEdgeSecurity(config);
        services.AddNpOnTracker(config);
        services.AddScoped<IAuthenticationService, StubAuthenticationService>();
        services.AddScoped<IAccountPermissionService, StubPermissionService>();
        services.TryAddSingleton<IEdgeAuthSnapshotClient, GrpcEdgeAuthSnapshotClient>();
        services.AddNpOnEdgeAuthSync(config);
        services.TryAddSingleton<IPermissionCatalogSyncTransport, GrpcPermissionCatalogSyncTransport>();
        services.AddNpOnPermissionCatalogSync(config);
        services.AddNpOnReadinessCheck<SsoEdgeReadinessCheck>();

        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        Assert.NotNull(sp.GetRequiredService<ITokenRevocationCache>());
        Assert.NotNull(sp.GetRequiredService<IEdgePermissionEvaluator>());
        Assert.NotNull(sp.GetRequiredService<IJwksKeyProvider>());
        var hosted = sp.GetServices<IHostedService>().OfType<EdgeAuthSyncHostedService>().Single();
        Assert.NotNull(hosted);
        Assert.NotNull(sp.GetServices<IHostedService>().OfType<PermissionCatalogSyncHostedService>().Single());
        Assert.NotNull(sp.GetServices<IReadinessCheck>().OfType<SsoEdgeReadinessCheck>().Single());
    }

    [Fact]
    public async Task AccountHostingApp_WithScopedGrpcHeaderConfig_PassesValidateScopesAndActivatesCleanly()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddHttpContextAccessor();
        services.AddNpOnGrpc();
        services.AddSingleton<IInterServiceTokenService>(new InterServiceTokenService(
            "NpOn-Regression-InterService-Secret-Key-At-Least-32-Chars!",
            TimeSpan.FromHours(1),
            TimeSpan.FromHours(2)));
        services.AddScoped<GrpcHeaderConfig>(sp => new GrpcHeaderConfig(
            EGrpcEndUseType.InternalServer,
            null,
            sp.GetRequiredService<IInterServiceTokenService>(),
            "NpOn.AccountService"));
        services.AddScoped<IAuthenticationService, StubAuthenticationService>();
        services.AddHostedService<AccountHostingApp>();

        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var hosted = Assert.Single(sp.GetServices<IHostedService>());
        Assert.IsType<AccountHostingApp>(hosted);

        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void LocalQueryCatalog_AccountAndTrackerResolvers_PassValidateScopesAndValidateOnBuild()
    {
        string accountDb = Path.Combine(AppContext.BaseDirectory, "Catalog", "account_queries.db");
        string trackerDb = Path.Combine(AppContext.BaseDirectory, "Catalog", "tracker_queries.db");
        Assert.True(File.Exists(accountDb) || File.Exists(trackerDb), "Expected copied Catalog/*.db in output directory.");

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILocalDbParamTypeResolver, PostgresLocalDbParamTypeResolver>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILocalDbParamTypeResolver, ClickHouseLocalDbParamTypeResolver>());
        services.AddNpOnLocalQueryCatalog(opt =>
        {
            opt.CatalogDbPath = File.Exists(accountDb) ? accountDb : trackerDb;
            opt.ServiceName = File.Exists(accountDb) ? "AccountService" : "TrackerService";
            opt.AutoSeedIfMissing = false;
            opt.ReadOnlyAfterSeed = true;
        });

        using var sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var client = sp.GetRequiredService<ILocalQueryCatalogClient>();
        Assert.True(client.Count > 0);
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
    public void GrpcQuery_CommonQueryAndCommonAbsQuery_RoundTripThroughProtobufNetDeepClone()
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

        var login = new AccountLoginQuery
        {
            UserName = "alice",
            AuthType = EAuthentication.WebApp,
            ClientId = "sso-regression",
            QueryUtcTime = utcNow
        };

        var clonedLogin = Assert.IsType<AccountLoginQuery>(Serializer.DeepClone<BaseAccountCommand>(login));
        Assert.Equal("alice", clonedLogin.UserName);
        Assert.Equal("sso-regression", clonedLogin.ClientId);
    }

    [Fact]
    public void SharedGrpcClientResolver_AddConnectService_PreservesExplicitUrlOverEnumFallback()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddHttpContextAccessor();
        services.AddNpOnGrpc();
        services.AddScoped<GrpcHeaderConfig>(_ => new GrpcHeaderConfig(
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

    private sealed class StubAuthenticationService : IAuthenticationService
    {
        public Task<CommonResponse<AccountLoginRModel>> Signup(AccountSignupCommand command) => throw new NotImplementedException();
        public Task<CommonResponse<bool>> ChangeAccountStatus(AccountSetStatusCommand command) => throw new NotImplementedException();
        public Task<CommonResponse<bool>> ChangeAccountPassword(AccountChangePasswordCommand command) => throw new NotImplementedException();
        public Task<CommonResponse<AccountLoginRModel>> Login(AccountLoginQuery query) => throw new NotImplementedException();
        public Task<CommonResponse<AccountLoginRModel>> RefreshToken(AccountRefreshTokenQuery query) => throw new NotImplementedException();
        public Task<CommonResponse<AccountLoginRModel>> GetLogonTokenBySessionId(AccountGetLogonInfoBySessionIdQuery query) => throw new NotImplementedException();
        public Task<CommonResponse<bool>> IsValidLogonPermissionExceptionControllers(AccountPermissionExceptionCachingCheckValidQuery query) => throw new NotImplementedException();
        public Task<CommonResponse<string>> LogOut(AccountLogoutQuery query) => throw new NotImplementedException();
        public Task<CommonResponse<EdgeAuthSnapshotRModel>> GetEdgeAuthSnapshotAsync(EdgeAuthSnapshotRequest request) => throw new NotImplementedException();
    }

    private sealed class StubPermissionService : IAccountPermissionService
    {
        public Task<CommonResponse<AccountPermissionExceptionRModel[]?>> AccountPermissionExceptionQuickGetByAccountId(
            AccountPermissionExceptionGetByAccountIdQuery exceptionGetByAccountIdQuery) => throw new NotImplementedException();
        public Task<CommonResponse<bool>> SyncPermissionWithController(AccountPermissionControllerAddOrChangeCommand[] command) => throw new NotImplementedException();
        public Task<CommonResponse<bool>> ClearOldControllersVersion(AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand command) => throw new NotImplementedException();
        public Task<CommonResponse<bool>> AddOrChangeAccountPermissionException(AccountPermissionExceptionAddOrChangeCommand[] commands) => throw new NotImplementedException();
        public Task<CommonResponse<bool>> AddOrChangeManyAccountPermissionException(AccountPermissionExceptionAddOrChangeManyCommand command) => throw new NotImplementedException();
    }
}
