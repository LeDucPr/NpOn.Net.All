using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Common.Infrastructures.NpOn.PostgresExtCm.Results;
using Common.Infrastructures.NpOn.RabbitMqExtMs.Generics;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Hosting.AspNetCore;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Hosting.AspNetCore.Options;
using NpOn.LocalQueryCatalog;
using NpOn.Observability.Tracker;
using NpOn.Observability.Tracker.Extensions;
using NpOn.Security.Jwt;
using ProtoBuf.Grpc.Server;

namespace MicroServices.Account.Service.NpOn.AccountService;

/// <summary>
/// Composition Root for the <c>NpOn.AccountService</c> gRPC microservice.
/// Dual Kestrel bindings (<c>40004</c> HTTP/2 gRPC + <c>40104</c> HTTP/1.1 JWKS/Health/Metrics)
/// are configured through <see cref="HostingOptions"/>.
/// </summary>
public sealed class Program : GrpcWorkerProgram
{
    private const int DefaultObjectPoolSize = 100;

    protected override EInterServiceIdentity[] AllowedInterServiceIdentities =>
    [
        EInterServiceIdentity.Sso,
        EInterServiceIdentity.AccountService,
        EInterServiceIdentity.TrackerService
    ];

    private Program(string[] args) : base(args)
    {
    }

    public static async Task Main(string[] args)
    {
        var program = new Program(args);
        await program.RunAsync().ConfigureAwait(false);
    }

    protected override Task ConfigureServices(IServiceCollection services)
    {
        IConfiguration? configuration = services
            .FirstOrDefault(d => d.ServiceType == typeof(IConfiguration))
            ?.ImplementationInstance as IConfiguration;

        services.AddNpOnKestrel()
            .AddNpOnGrpc();

        services.AddScoped<GrpcHeaderConfig>(sp =>
        {
            string serviceName = sp.GetRequiredService<IOptions<HostingAppOptions>>().Value.Name;
            return new GrpcHeaderConfig(
                EGrpcEndUseType.InternalServer,
                null,
                sp.GetRequiredService<IInterServiceTokenService>(),
                serviceName);
        });

        if (configuration is not null)
        {
            string? trackerUrl = configuration.ResolveConfigValue(EUrlConfiguration.TrackerServiceUrl);
            if (!string.IsNullOrWhiteSpace(trackerUrl))
            {
                services.AddConnectService(
                    new TrackerServiceClientResolver(),
                    configuration,
                    EUrlConfiguration.TrackerServiceUrl);
            }
        }

        services.AddNpOnLocalQueryCatalog();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILocalDbParamTypeResolver, PostgresLocalDbParamTypeResolver>());

        services.AddOptions<JwtIssuerOptions>()
            .BindConfiguration(JwtIssuerOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<AccountTokenCacheOptions>()
            .BindConfiguration(AccountTokenCacheOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<AsymmetricJwtTokenIssuer>();
        services.AddSingleton<AccountSchemaBootstrapState>();

        IObjectPoolStore poolStore = new ObjectPoolStore().PreAllocate(
            static () => new PostgresResultSetWrapper(),
            DefaultObjectPoolSize);

        services.AddNpOnData(opt => opt.ObjectPoolStore = poolStore)
            .AddPostgres(poolStore: poolStore)
            .AddPostgresReadReplicas(poolStore: poolStore, configuration: configuration)
            .AddRedis();

        bool isUseRabbitMq = configuration?.GetValue("Messaging:RabbitMq:Enabled", true) ?? true;
        if (isUseRabbitMq)
        {
            services.AddNpOnRabbitMq();
        }

        services.AddNpOnSaga(opt => opt.DefaultMaxOccRetries = 3)
            .UsePostgresOutbox()
            .UsePostgresInbox(opt => opt.MaxRetryBeforeDeadLetter = 3)
            .UseResilientRabbitMq(opt => opt.TeardownTimeoutMs = 500)
            .UseRabbitMqOutboxRelay(opt =>
            {
                opt.Enabled = isUseRabbitMq;
                opt.ExchangeName = "NpOn.V3.AccountService.Saga";
                opt.DeadLetterExchangeName = "NpOn.V3.AccountService.Saga.DLX";
                opt.DeadLetterQueueName = "NpOn.V3.AccountService.Saga.DLQ";
                opt.DeadLetterRoutingKey = "NpOn.V3.AccountService.Saga.DLQ";
                opt.PollIntervalMs = 200;
                opt.MaxRetryCount = 25;
                opt.StaleProcessingRecoverySeconds = 120;
            })
            .UsePostgresDeltaAudit(opt => opt.FlushIntervalMs = 50);

        services.AddOptions<SagaOutboxRelayOptions>()
            .Configure<IServiceProvider>((opts, sp) =>
                EdgeAuthOutboxPublisher.RegisterEdgeAuthPublishers(
                    opts,
                    sp.GetService<IRabbitMqConnection>()));

        services.AddNpOnTracker()
            .AddBatchShipper<TrackerGrpcLogBatchShipper>();

        bool isStartAsync = configuration?.GetValue("App:IsStartAsync", false) ?? false;
        if (isStartAsync)
        {
            services.AddHostedService<HostingApp>();
        }

        services.AddTransient<IAccountInfoService, AccountInfoService>();
        services.AddTransient<IAuthenticationService, AuthenticationService>();
        services.AddTransient<IAccountPermissionService, AccountPermissionService>();
        services.AddTransient<IAccountPermissionInternalService, AccountPermissionService>();
        services.AddTransient<IAccountGroupService, AccountGroupService>();

        services.AddTransient<IAccountInfoStorageAdapter, AccountInfoStorageAdapter>();
        services.AddTransient<IAccountPermissionStorageAdapter, AccountPermissionStorageAdapter>();
        services.AddTransient<IAuthenticationStorageAdapter, AuthenticationStorageAdapter>();
        services.AddSingleton<IAccountTokenAndPermissionRedisRepository, AccountTokenAndPermissionRedisRepository>();
        services.AddSingleton<IAccountAuthSnapshotStore, AccountAuthSnapshotStore>();
        services.AddTransient<IAccountGroupStorageAdapter, AccountGroupStorageAdapter>();
        services.AddTransient<IAccountDbQueryExecutor, AccountDbQueryExecutor>();

        // Service-entry gRPC authorization + in-process Edge auth hydration + sorted content-hash catalog sync
        services.AddNpOnGrpcAuthorization(configuration);
        services.TryAddSingleton<IEdgeAuthSnapshotClient, InProcessAccountEdgeAuthSnapshotClient>();
        if (isUseRabbitMq)
        {
            services.TryAddSingleton<IEdgeAuthInvalidationTransport, AccountRabbitMqEdgeAuthInvalidationTransport>();
        }
        services.AddNpOnEdgeAuthSync(configuration);

        services.TryAddSingleton<IPermissionCatalogSyncTransport, InProcessPermissionCatalogSyncTransport>();
        services.AddNpOnPermissionCatalogSync(configuration);

        services.AddNpOnReadinessCheck<AccountServiceReadinessCheck>();

        return Task.CompletedTask;
    }

    protected override Task ConfigurePipeline(WebApplication app)
    {
        app.MapGrpcService<AccountInfoService>();
        app.MapGrpcService<AuthenticationService>();
        app.MapGrpcService<AccountPermissionService>();
        app.MapGrpcService<AccountGroupService>();
        app.MapCodeFirstGrpcReflectionService();
        app.ExportStandaloneProtoFileOnDev(typeof(IAuthenticationService).Assembly);

        app.MapGet("/.well-known/jwks.json", (AsymmetricJwtTokenIssuer issuer) =>
                Results.Content(issuer.GetJwksJson(), "application/json"))
            .AllowAnonymous();

        // S2S-protected internal endpoints (covered by GrpcServerAuthMiddleware)
        app.MapGet("/internal/edge-auth-snapshot", async (
            IAccountAuthSnapshotStore snapshotStore,
            CancellationToken cancellationToken) =>
        {
            EdgeAuthSnapshotRModel snapshot = await snapshotStore
                .GetSnapshotAsync(cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(AccountEdgeSnapshotMapper.ToPlatformModel(snapshot));
        });

        app.MapPost("/internal/permission-catalog/sync", async (
            PermissionCatalogSyncBatch batch,
            IAccountPermissionService permissionService) =>
        {
            if (batch is null || batch.Entries.Count == 0)
            {
                return Results.Ok(new { synced = true, count = 0 });
            }

            AccountPermissionControllerAddOrChangeCommand[] commands =
                AccountEdgeSnapshotMapper.ToControllerCommands(batch);
            CommonResponse<bool> syncResult = await permissionService
                .SyncPermissionWithController(commands)
                .ConfigureAwait(false);

            if (!syncResult.Status || !syncResult.Data)
            {
                return Results.Json(
                    new
                    {
                        synced = false,
                        hostCode = batch.HostCode,
                        errors = syncResult.ErrorMessages
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Ok(new
            {
                synced = true,
                hostCode = batch.HostCode,
                versionId = batch.VersionId,
                count = commands.Length
            });
        });

        app.MapTrackerClientMetrics();

        return Task.CompletedTask;
    }
}
