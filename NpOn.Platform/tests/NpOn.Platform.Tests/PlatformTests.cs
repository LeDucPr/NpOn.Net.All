using System.Reflection;
using System.ServiceModel;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
using Microsoft.Extensions.DependencyInjection;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Hosting.AspNetCore;
using NpOn.Observability.Tracker;
using NpOn.Security.EdgeSync;
using NpOn.Security.Grpc.Interceptors;
using NpOn.Security.Jwt;

namespace NpOn.Platform.Tests;

[ServiceContract]
public interface ISamplePlatformContract
{
    ValueTask<CommonResponse> PingAsync();
}

public class PlatformTests
{
    [Fact]
    public void PlatformDi_BuildsWithValidateScopesAndValidateOnBuild()
    {
        var services = new ServiceCollection();
        services.AddNpOnCodeFirstGrpc();
        services.AddNpOnEdgeSecurity();
        services.AddNpOnObservabilityTracker();

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        Assert.NotNull(provider.GetRequiredService<ITokenRevocationCache>());
        Assert.NotNull(provider.GetRequiredService<IEdgePermissionEvaluator>());
        Assert.NotNull(provider.GetRequiredService<ITrackerLogPublisher>());
        Assert.NotNull(provider.GetRequiredService<ISagaTelemetryObserver>());
    }

    [Fact]
    public async Task EdgeSecurity_FailsClosedOnMissingOrRevokedSession()
    {
        var cache = new InMemoryTokenRevocationCache();
        Assert.True(await cache.IsRevokedAsync(string.Empty));
        Assert.False(await cache.IsRevokedAsync("sid-valid-1"));

        await cache.MarkRevokedAsync("sid-valid-1", DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.True(await cache.IsRevokedAsync("sid-valid-1"));

        var evaluator = new FailClosedEdgePermissionEvaluator();
        Assert.False(await evaluator.IsAuthorizedAsync(string.Empty, 1L, 1L, "Account.Read", 1));
        Assert.False(await evaluator.IsAuthorizedAsync("acc-1", 0L, 1L, "Account.Read", 1));
        Assert.True(await evaluator.IsAuthorizedAsync("acc-1", 1L, 1L, "Account.Read", 1));
    }

    [Fact]
    public void Observability_MasksBearerAndJsonSecrets_AndHostingRetiresHttpCommonProgram()
    {
        string masked = SensitiveDataMasker.Mask("Authorization: Bearer abc.def.ghi {\"password\":\"s3cr3t\"}");
        Assert.DoesNotContain("abc.def.ghi", masked);
        Assert.DoesNotContain("s3cr3t", masked);
        Assert.Contains("[REDACTED]", masked);

        Assert.True(typeof(CommonProgram).IsAssignableFrom(typeof(HttpEdgeProgram)));
        Assert.True(typeof(CommonProgram).IsAssignableFrom(typeof(GrpcWorkerProgram)));
        Assert.Null(typeof(HttpEdgeProgram).Assembly.GetType("Common.Applications.NpOn.CommonHttpApplication.HttpCommonProgram"));
        Assert.Null(typeof(HttpEdgeProgram).Assembly.GetType("NpOn.Hosting.AspNetCore.HttpCommonProgram"));

        string proto = AutoGenerateGrpcProtoExtensions.GenerateStandaloneProtoSchema(typeof(ISamplePlatformContract));
        Assert.Contains("syntax = \"proto3\";", proto);
    }

    [Fact]
    public void PlatformNamespacesAndContracts_MustBeStandardizedRecords_WithZeroLegacyNamespacesOrStaticConfigs()
    {
        Assembly[] platformAssemblies =
        [
            typeof(CommonResponse).Assembly,
            typeof(HttpEdgeProgram).Assembly,
            typeof(ITokenRevocationCache).Assembly,
            typeof(GrpcPermissionAuthorizationInterceptor).Assembly,
            typeof(IEdgeAuthSnapshotClient).Assembly,
            typeof(SensitiveDataMasker).Assembly
        ];

        string[] bannedLegacyNamespacePrefixes =
        [
            "Common.Applications.NpOn.",
            "Common.Extensions.NpOn.CommonGrpcContract",
            "Common.Extensions.NpOn.ICommonDb.DbResults.Grpc"
        ];

        foreach (Assembly asm in platformAssemblies)
        {
            foreach (Type type in asm.GetTypes())
            {
                string ns = type.Namespace ?? string.Empty;
                foreach (string banned in bannedLegacyNamespacePrefixes)
                {
                    Assert.False(
                        ns.StartsWith(banned, StringComparison.Ordinal),
                        $"Platform type {type.FullName} retains banned legacy namespace '{banned}'.");
                }
            }
        }

        // ApplicationConfigMode.Configs static cache must remain retired.
        Assert.Null(typeof(ApplicationConfigMode).GetProperty("Configs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));
        Assert.Null(typeof(ApplicationConfigMode).GetField("Configs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));

        // All NpOn.Grpc.Contracts envelopes/queries/base objects must be C# records.
        Type[] contractRecords =
        [
            typeof(CommonResponse),
            typeof(CommonResponse<>),
            typeof(CommonApiResponse),
            typeof(CommonApiResponse<>),
            typeof(GrpcQuery),
            typeof(CommonQuery),
            typeof(CommonAbsQuery),
            typeof(NpOnBaseGrpcObject)
        ];

        foreach (Type t in contractRecords)
        {
            Assert.NotNull(t.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.Instance));
        }
    }

    [Fact]
    public void PlatformAssemblies_MustHaveZeroNpOnCoreInfrasOrDbDriverReferences()
    {
        Assembly[] platformAssemblies =
        [
            typeof(CommonResponse).Assembly,
            typeof(HttpEdgeProgram).Assembly,
            typeof(ITokenRevocationCache).Assembly,
            typeof(GrpcPermissionAuthorizationInterceptor).Assembly,
            typeof(IEdgeAuthSnapshotClient).Assembly,
            typeof(SensitiveDataMasker).Assembly
        ];

        string[] forbidden =
        [
            "NpOn.Data",
            "NpOn.Saga",
            "NpOn.Messaging.Kafka",
            "NpOn.Messaging.RabbitMq",
            "Npgsql",
            "StackExchange.Redis"
        ];

        foreach (Assembly asm in platformAssemblies)
        {
            foreach (AssemblyName referenced in asm.GetReferencedAssemblies())
            {
                string name = referenced.Name ?? string.Empty;
                Assert.DoesNotContain(forbidden, f => name.StartsWith(f, StringComparison.OrdinalIgnoreCase));
            }
        }

        // NpOn.Security.Jwt and NpOn.Security.EdgeSync must remain completely decoupled from NpOn.Grpc.
        foreach (Assembly decoupledAsm in new[] { typeof(ITokenRevocationCache).Assembly, typeof(IEdgeAuthSnapshotClient).Assembly })
        {
            Assert.DoesNotContain(
                decoupledAsm.GetReferencedAssemblies(),
                r => string.Equals(r.Name, "NpOn.Grpc", StringComparison.OrdinalIgnoreCase));
        }

        // InterServiceOnlyAttribute lives in NpOn.Grpc so pure gRPC workers (e.g. TrackerService) need zero NpOn.Security.Jwt.
        Assert.Equal("NpOn.Grpc", typeof(InterServiceOnlyAttribute).Assembly.GetName().Name);
    }
}
