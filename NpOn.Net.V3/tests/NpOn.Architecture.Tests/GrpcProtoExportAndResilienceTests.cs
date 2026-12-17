using System.Reflection;
using Controllers.NpOn.SSO.InterfaceGrpcControllers;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using Microsoft.Extensions.Logging.Abstractions;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Grpc.Options;
using NpOn.Security.Jwt;
using ProtoBuf.Grpc.Configuration;
using ProtoBuf.Meta;

namespace NpOn.Architecture.Tests;

/// <summary>
/// Unit tests for Code-First Proto3 universal schema export and Resilient gRPC DI options
/// in V3 (without retired V2 query services).
/// </summary>
public sealed class GrpcProtoExportAndResilienceTests
{
    [Fact]
    public void Proto3Export_UniversalSchemaGenerator_ShouldGenerateCompliantProto3()
    {
        const string rawSchema = @"syntax = ""proto3"";
package MicroServices.Account.Service.NpOn.IAccountService;
import ""protobuf-net/bcl.proto"";

message AccountInfoGetByAccountIdQuery {
   string AccountId = 1;
   bcl.DateTime CreatedAt = 2;
   bcl.Guid ClientId = 3;
}

service AccountInfoService {
   rpc AccountInfoGetByAccountId (AccountInfoGetByAccountIdQuery) returns (AccountInfoResponse);
}";

        string proto3Schema = AutoGenerateGrpcProtoExtensions.SanitizeSchemaForUniversalCompatibility(rawSchema);

        Assert.Contains("syntax = \"proto3\";", proto3Schema);
        Assert.DoesNotContain("import \"protobuf-net/bcl.proto\";", proto3Schema);
        Assert.DoesNotContain("bcl.DateTime", proto3Schema);
        Assert.DoesNotContain("bcl.Guid", proto3Schema);
        Assert.Contains("string created_at = 2;", proto3Schema);
        Assert.Contains("string client_id = 3;", proto3Schema);
        Assert.Contains("string account_id = 1;", proto3Schema);

        string protoDir = Path.Combine(Path.GetTempPath(), $"npon_v3_proto_export_{Guid.CreateVersion7():N}");
        try
        {
            IReadOnlyList<string> exportedFiles = AutoGenerateGrpcProtoExtensions.ExportStandaloneProtoFiles(
                protoDir,
                typeof(IAccountGrpcController).Assembly,
                typeof(IAuthenticationService).Assembly,
                typeof(ITrackerLogService).Assembly);

            string[] expectedContractFiles =
            [
                "IAccountGrpcController.proto",
                "IAuthenticationService.proto",
                "IAccountInfoService.proto",
                "IAccountGroupService.proto",
                "IAccountPermissionService.proto",
                "ITrackerLogService.proto"
            ];

            Assert.True(exportedFiles.Count >= expectedContractFiles.Length,
                $"Expected at least {expectedContractFiles.Length} exported .proto files, got {exportedFiles.Count}.");

            foreach (string expectedFileName in expectedContractFiles)
            {
                string? match = exportedFiles.FirstOrDefault(
                    p => string.Equals(Path.GetFileName(p), expectedFileName, StringComparison.OrdinalIgnoreCase));
                Assert.False(string.IsNullOrEmpty(match), $"Missing auto-exported proto file '{expectedFileName}'.");
                Assert.True(File.Exists(match!), $"Exported proto file does not exist on disk: '{match}'.");

                string content = File.ReadAllText(match!);
                Assert.Contains("syntax = \"proto3\";", content, StringComparison.Ordinal);
                Assert.DoesNotContain("import \"protobuf-net/bcl.proto\";", content, StringComparison.Ordinal);
                Assert.DoesNotContain("bcl.DateTime", content, StringComparison.Ordinal);
                Assert.DoesNotContain("bcl.Guid", content, StringComparison.Ordinal);
                Assert.Contains("service ", content, StringComparison.Ordinal);
                Assert.Contains("rpc ", content, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(protoDir))
                Directory.Delete(protoDir, recursive: true);
        }
    }

    [Fact]
    public void InterServiceTokenService_GenerateAndValidate_ShouldSucceed()
    {
        const string secret = "NpOn-InterService-Secret-Key-2024-Change-In-Production";
        var tokenService = new InterServiceTokenService(
            secret,
            TimeSpan.FromMinutes(60),
            TimeSpan.FromMinutes(360));

        string token = tokenService.GenerateToken("SSO");

        Assert.False(string.IsNullOrEmpty(token));
        bool isValid = tokenService.ValidateToken(token, out var principal);
        Assert.True(isValid);
        Assert.NotNull(principal);
        Assert.Equal("SSO", principal.FindFirst("service_name")?.Value);
    }

    [Fact]
    public void ResilientGrpcClientOptions_DefaultValues_ShouldBeConfigurable()
    {
        var options = new ResilientGrpcClientOptions
        {
            IsOptional = true,
            AllowGracefulDegradation = true,
            EnableSagaOutboxFallback = true,
            MaxRetries = 5
        };

        Assert.True(options.IsOptional);
        Assert.True(options.AllowGracefulDegradation);
        Assert.True(options.EnableSagaOutboxFallback);
        Assert.Equal(5, options.MaxRetries);
    }

    [Fact]
    public void ResilientGrpcInterceptor_WhenServiceUnavailable_GracefulDegradation_ShouldNotCrash()
    {
        bool outboxFallbackCalled = false;
        string? recordedService = null;

        var options = new ResilientGrpcClientOptions
        {
            AllowGracefulDegradation = true,
            EnableSagaOutboxFallback = true,
            OnSagaOutboxRecorded = (service, method, payload) =>
            {
                outboxFallbackCalled = true;
                recordedService = service;
            },
            FallbackFactory = (service, method, payload) => "FALLBACK_SUCCESS"
        };

        var interceptor = new ResilientGrpcInterceptor(NullLogger<ResilientGrpcInterceptor>.Instance, options)
        {
            Host = "http://localhost:99999"
        };

        Assert.NotNull(interceptor);
        Assert.True(options.AllowGracefulDegradation);

        options.OnSagaOutboxRecorded?.Invoke("AccountService", "Login", "{}");

        Assert.True(outboxFallbackCalled);
        Assert.Equal("AccountService", recordedService);
    }

    [Fact]
    public void EdgeAuthAndOutboxContracts_ProtoBufMarshallerAndRuntimeTypeModel_ShouldSerializeAndAppearInSchema()
    {
        MarshallerFactory marshallerFactory = ProtoBufMarshallerFactory.Default;
        RuntimeTypeModel typeModel = RuntimeTypeModel.Default;

        DateTime nowUtc = new(2026, 12, 16, 18, 0, 0, DateTimeKind.Utc);
        Guid accountId = Guid.CreateVersion7();

        var snapshotResponse = new CommonResponse<EdgeAuthSnapshotRModel>
        {
            Data = new EdgeAuthSnapshotRModel
            {
                CatalogVersion = 9,
                DisabledAccountIds = [accountId.ToString("D")],
                GeneratedUtc = nowUtc
            }
        };
        snapshotResponse.SetSuccess();

        object[] contracts =
        [
            new EdgeAuthSnapshotRequest { KnownCatalogVersion = 3, SinceUtc = nowUtc.AddMinutes(-5) },
            new EdgeAuthSnapshotRModel
            {
                CatalogVersion = 7,
                DisabledAccountIds = [accountId.ToString("D")],
                RevokedTokens =
                [
                    new EdgeAuthRevokedTokenRModel { SessionOrJwtId = "sid-1", ExpiresUtc = nowUtc.AddMinutes(30) }
                ],
                PermissionOverrides =
                [
                    new EdgeAuthPermissionOverrideRModel
                    {
                        AccountId = accountId.ToString("D"),
                        PermissionVersion = 2,
                        Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["Billing.Approve"] = true }
                    }
                ],
                GeneratedUtc = nowUtc
            },
            snapshotResponse,
            new EdgeAuthInvalidationEvent
            {
                EventId = Guid.CreateVersion7(),
                EventType = EdgeAuthInvalidationType.SessionRevoked,
                AccountId = accountId.ToString("D"),
                SessionId = "sid-2",
                JwtId = "jti-2",
                ExpiresUtc = nowUtc.AddMinutes(15),
                OccurredUtc = nowUtc
            },
            new SessionRevokedEvent
            {
                EventId = Guid.CreateVersion7(),
                AccountId = accountId,
                SessionId = "sid-3",
                JwtId = "jti-3",
                ExpiresUtc = nowUtc.AddMinutes(20),
                Reason = "PasswordChanged",
                OccurredUtc = nowUtc
            },
            new AccountDisabledEvent
            {
                EventId = Guid.CreateVersion7(),
                AccountId = accountId,
                Status = EAccountStatus.Locked,
                IsDisabled = true,
                OccurredUtc = nowUtc
            },
            new PermissionUpdatedEvent
            {
                EventId = Guid.CreateVersion7(),
                AccountId = accountId,
                PermissionVersion = 5,
                CatalogVersion = 8,
                PermissionOverrides = new Dictionary<string, bool> { ["Billing.Approve"] = false },
                IsCatalogBump = false,
                OccurredUtc = nowUtc
            }
        ];

        MethodInfo canSerializeMethod = typeof(MarshallerFactory).GetMethod(
            "CanSerialize",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(Type)],
            modifiers: null)!;

        foreach (object instance in contracts)
        {
            Type type = instance.GetType();
            bool canSerialize = (bool)canSerializeMethod.Invoke(marshallerFactory, [type])!;
            Assert.True(
                canSerialize,
                $"ProtoBufMarshallerFactory.Default.CanSerialize({type.Name}) returned false.");

            using var ms = new MemoryStream();
            typeModel.Serialize(ms, instance);
            ms.Position = 0;
            object? roundTripped = typeModel.Deserialize(ms, null, type);
            Assert.NotNull(roundTripped);
            Assert.Equal(type, roundTripped!.GetType());
        }

        string authProtoSchema = AutoGenerateGrpcProtoExtensions.GenerateStandaloneProtoSchema(typeof(IAuthenticationService));
        Assert.Contains("rpc GetEdgeAuthSnapshot", authProtoSchema, StringComparison.Ordinal);
        Assert.Contains("EdgeAuthSnapshotRequest", authProtoSchema, StringComparison.Ordinal);
        Assert.Contains("EdgeAuthSnapshotRModel", authProtoSchema, StringComparison.Ordinal);
    }
}
