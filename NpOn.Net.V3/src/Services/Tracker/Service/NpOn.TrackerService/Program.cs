using Common.Applications.ApplicationsExtensions.NpOn.ClickHouseAppExtUse;
using Common.Applications.ApplicationsExtensions.NpOn.RedisAppExtUse;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using MicroServices.Tracker.Service.NpOn.TrackerService.Security;
using MicroServices.Tracker.Service.NpOn.TrackerService.Services;
using MicroServices.Tracker.StorageAdapter.NpOn.TrackerStorageAdapter;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Extensions;
using NpOn.Hosting.AspNetCore;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Hosting.AspNetCore.Options;
using NpOn.LocalQueryCatalog;
using NpOn.Security.Jwt;
using ProtoBuf.Grpc.Server;

namespace MicroServices.Tracker.Service.NpOn.TrackerService;

/// <summary>
/// Composition Root for the <c>NpOn.TrackerService</c> telemetry and log-ingestion gRPC microservice.
/// Dual Kestrel bindings (<c>40003</c> HTTP/2 gRPC + <c>40013</c> HTTP/1.1 Health/Metrics)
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

        services.AddNpOnLocalQueryCatalog();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILocalDbParamTypeResolver, ClickHouseLocalDbParamTypeResolver>());

        IObjectPoolStore poolStore = new ObjectPoolStore().PreAllocate(
            static () => new NpOnWrapperResult(),
            DefaultObjectPoolSize);

        var dataBuilder = services.AddNpOnData(opt => opt.ObjectPoolStore = poolStore);

        bool isUseClickHouse = configuration?.GetValue("Databases:ClickHouse:Enabled", true) ?? true;
        if (isUseClickHouse)
        {
            dataBuilder
                .AddClickHouse(poolStore: poolStore)
                .AddClickHouseReadReplicas(poolStore: poolStore, configuration: configuration);

            services.AddTransient<ISystemLogStorageAdapter>(sp => new SystemLogStorageAdapter(
                sp.GetRequiredService<IClickHouseFactoryWrapper>(),
                sp.GetRequiredService<ILocalQueryCatalogClient>()));
        }

        bool isUseRedis = configuration?.GetValue("Databases:Redis:Enabled", false) ?? false;
        if (isUseRedis)
        {
            dataBuilder.AddRedis();
        }

        bool isUseKafka = configuration?.GetValue("Messaging:Kafka:Enabled", false) ?? false;
        if (isUseKafka)
        {
            services.AddNpOnKafka();
        }

        bool isUseRabbitMq = configuration?.GetValue("Messaging:RabbitMq:Enabled", true) ?? true;
        if (isUseRabbitMq)
        {
            services.AddNpOnRabbitMq();
            services.TryAddSingleton<IEdgeAuthInvalidationTransport, TrackerRabbitMqEdgeAuthInvalidationTransport>();
        }

        services.AddSingleton<ITrackerLogIngestionQueue, TrackerLogPartitionedQueue>();
        services.AddSingleton<ITrackerLogBatchSink, ClickHouseKafkaTrackerLogSink>();
        services.AddHostedService<TrackerLogBatchWriterService>();

        bool isStartAsync = configuration?.GetValue("App:IsStartAsync", false) ?? false;
        if (isStartAsync)
        {
            services.AddHostedService<HostingApp>();
        }

        services.AddTransient<ITrackerLogService, TrackerLogService>();

        // Service-entry gRPC authorization + Edge auth sync (zero AccountService coupling) + sorted catalog sync
        services.AddNpOnGrpcAuthorization(configuration);
        services.AddNpOnEdgeAuthSync(configuration);
        services.AddNpOnPermissionCatalogSync(configuration);
        services.AddNpOnReadinessCheck<TrackerServiceReadinessCheck>();

        return Task.CompletedTask;
    }

    protected override Task ConfigurePipeline(WebApplication app)
    {
        app.MapGrpcService<TrackerLogService>();
        app.MapCodeFirstGrpcReflectionService();
        app.ExportStandaloneProtoFileOnDev(typeof(ITrackerLogService).Assembly);

        app.MapGet("/metrics", (ITrackerLogIngestionQueue queue) =>
                Results.Text(TrackerLogMetrics.Collect(queue), "text/plain; version=0.0.4"))
            .AllowAnonymous();

        app.MapGet("/metrics/json", (ITrackerLogIngestionQueue queue) =>
                Results.Json(TrackerLogMetrics.CollectJson(queue)))
            .AllowAnonymous();

        return Task.CompletedTask;
    }
}
