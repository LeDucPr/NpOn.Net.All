using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonMode;
using Controllers.NpOn.SSO.Controllers;
using Controllers.NpOn.SSO.Security;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NpOn.EdgeAuth.RabbitMq;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Hosting.AspNetCore.Options;
using NpOn.Observability.Tracker;
using NpOn.Observability.Tracker.Extensions;
using NpOn.Security.EdgeSync;
using NpOn.Security.Grpc;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Middlewares;
using ProtoBuf.Grpc.Server;
using NpOn.Hosting.AspNetCore.Health;

namespace Controllers.NpOn.SSO;

/// <summary>
/// Composition Root for the <c>NpOn.SSO</c> Stateless HTTP Edge &amp; Public gRPC Gateway.
/// Dual Kestrel listeners (<c>:14023</c> Http1AndHttp2 + <c>:15023</c> Http2 h2c) are bound
/// through <see cref="HostingOptions"/>.
/// </summary>
public sealed class SsoEdgeProgram : HttpEdgeProgram
{
    protected override EInterServiceIdentity[] AllowedInterServiceIdentities =>
    [
        EInterServiceIdentity.AccountService
    ];

    public SsoEdgeProgram(string[] args) : base(args)
    {
    }

    public static async Task Main(string[] args)
    {
        var program = new SsoEdgeProgram(args);
        await program.RunAsync().ConfigureAwait(false);
    }

    protected override async Task ConfigureServices(IServiceCollection services)
    {
        await base.ConfigureServices(services).ConfigureAwait(false);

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

        string? accountUrl = configuration?.ResolveConfigValue(EUrlConfiguration.AccountServiceUrl)
                             ?? configuration?["ServiceUrls:AccountService"];
        if (!string.IsNullOrWhiteSpace(accountUrl))
        {
            services.AddConnectService(new AccountServiceClientResolver(), accountUrl);
        }

        string? trackerUrl = configuration?.ResolveConfigValue(EUrlConfiguration.TrackerServiceUrl);
        if (!string.IsNullOrWhiteSpace(trackerUrl))
        {
            services.AddConnectService(new TrackerServiceClientResolver(), trackerUrl);
        }

        services.AddNpOnEdgeSecurity(configuration);
        services.AddNpOnGrpcAuthorization(configuration);
        services.AddNpOnTracker(configuration);

        bool isUseRabbitMq = configuration?.GetValue("Messaging:RabbitMq:Enabled", true) ?? true;
        if (isUseRabbitMq)
        {
            services.AddNpOnRabbitMq();
            services.AddNpOnRabbitMqEdgeAuthInvalidation();
        }

        services.TryAddSingleton<IEdgeAuthSnapshotClient, GrpcEdgeAuthSnapshotClient>();
        services.AddNpOnEdgeAuthSync(configuration);

        services.TryAddSingleton<IPermissionCatalogSyncTransport, GrpcPermissionCatalogSyncTransport>();
        services.AddNpOnPermissionCatalogSync(configuration);

        services.AddNpOnReadinessCheck<SsoEdgeReadinessCheck>();
    }

    protected override void ConfigurePreAuthPipeline(WebApplication app)
    {
        app.UseTrackerGatewayLogging();
        app.UseTokenValidation();
    }

    protected override Task ConfigurePipeline(WebApplication app)
    {
        app.MapGrpcService<AccountController>();
        app.MapCodeFirstGrpcReflectionService();
        app.ExportStandaloneProtoFileOnDev(typeof(SsoEdgeProgram).Assembly);

        app.UsePermissionValidation();
        app.MapTrackerClientMetrics();

        return Task.CompletedTask;
    }
}
