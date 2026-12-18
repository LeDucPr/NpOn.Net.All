using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonInternalCache;
using Common.Extensions.NpOn.CommonMode;
using Controllers.NpOn.SSO.Controllers;
using Controllers.NpOn.SSO.InterfaceGrpcControllers;
using Controllers.NpOn.SSO.OutputModels;
using Controllers.NpOn.SSO.Requests;
using Grpc.Net.Client;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore;
using NpOn.Hosting.AspNetCore.Extensions;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.Security.EdgeSync;
using NpOn.Security.EdgeSync.Services;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;

namespace NpOn.Integration.Tests;

public sealed class SsoVersionedRoutingIntegrationTests
{
    private const string TestIssuer = "https://sso.npon.local";
    private const string TestAudience = "npon-api";

    static SsoVersionedRoutingIntegrationTests()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
    }

    [Fact]
    public void PermissionCatalogSyncService_MultiRouteSsoControllers_DeduplicatesCleanlyWithZeroDuplicates()
    {
        var syncService = new PermissionCatalogSyncService();
        PermissionCatalogSyncBatch batch1 = syncService.BuildCatalogBatch(typeof(AccountController).Assembly);
        PermissionCatalogSyncBatch batch2 = syncService.BuildCatalogBatch(typeof(AccountController).Assembly);

        Assert.Equal("NpOn.SSO", batch1.HostCode);
        Assert.NotEmpty(batch1.Entries);
        Assert.Equal(batch1.VersionId, batch2.VersionId);

        string[] distinctCodes = batch1.Entries
            .Select(static e => e.Code)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(batch1.Entries.Count, distinctCodes.Length);
        Assert.Equal(10, batch1.Entries.Count);
        Assert.Contains(batch1.Entries, e => e.Code == AccountPermissionCodes.AccountStatusChange);
        Assert.Contains(batch1.Entries, e => e.Code == AccountPermissionCodes.AccountInfoRead);
        Assert.Contains(batch1.Entries, e => e.Code == AccountPermissionCodes.AccountGroupManage);
    }

    [Fact]
    public void SsoAppsettingsYaml_ContainsAllRequiredVersionedAnonymousPathPrefixes()
    {
        string ssoYamlPath = Path.Combine(
            LiveTestEndpoints.FindV3RepoRoot(),
            "src", "Gateways", "NpOn.SSO", "appsettings.yaml");
        Assert.True(File.Exists(ssoYamlPath), $"Missing NpOn.SSO appsettings.yaml at '{ssoYamlPath}'.");

        IConfigurationRoot config = new ConfigurationBuilder()
            .AddYamlFile(ssoYamlPath, optional: false)
            .Build();

        EdgeSecurityOptions opts = new();
        config.GetSection(EdgeSecurityOptions.SectionName).Bind(opts);

        string[] expectedPrefixes =
        [
            "/.well-known/jwks.json",
            "/healthz",
            "/metrics",
            "/v1/GatewayHealth/ping",
            "/api/v1/GatewayHealth/ping",
            "/api/v3/GatewayHealth/ping",
            "/api/v1/Account/Login",
            "/v1/Account/Login",
            "/api/v1/Account/Signup",
            "/v1/Account/Signup",
            "/api/v1/Account/RefreshToken",
            "/v1/Account/RefreshToken"
        ];

        foreach (string expected in expectedPrefixes)
        {
            Assert.Contains(expected, opts.AnonymousPathPrefixes);
        }
    }

    [Fact]
    public async Task SsoVersionedRouting_EndToEnd_V1_ApiV1_LegacyApi_Grpc_RbacOverrides_And404()
    {
        string ssoYamlPath = Path.Combine(
            LiveTestEndpoints.FindV3RepoRoot(),
            "src", "Gateways", "NpOn.SSO", "appsettings.yaml");

        IConfigurationRoot config = new ConfigurationBuilder()
            .AddYamlFile(ssoYamlPath, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EdgeSecurity:Issuer"] = TestIssuer,
                ["EdgeSecurity:Audience"] = TestAudience,
                ["EdgeSecurity:FailClosedOnStoreOutage"] = "true",
                ["EdgeSecurity:MaxStaleWindowSeconds"] = "300"
            })
            .Build();

        var jwtOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = TestIssuer,
            Audience = TestAudience,
            AllowEphemeralDevKey = true
        };
        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(jwtOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        Guid regularUserId = IndexerMode.CreateGuidV7();
        Guid adminUserId = IndexerMode.CreateGuidV7();
        Guid targetUserId = IndexerMode.CreateGuidV7();

        IssuedJwtToken regularUserJwt = issuer.IssueToken(
            new AccountRModel
            {
                Id = regularUserId,
                UserName = "v1_regular_user",
                Status = EAccountStatus.Active,
                Permission = EPermission.User
            },
            EAuthentication.WebApp,
            ELoginType.Default,
            permissionVersion: 10L);

        IssuedJwtToken blockedAdminJwt = issuer.IssueToken(
            new AccountRModel
            {
                Id = adminUserId,
                UserName = "v1_blocked_admin",
                Status = EAccountStatus.Active,
                Permission = EPermission.Administrator
            },
            EAuthentication.WebApp,
            ELoginType.Default,
            permissionVersion: 10L);

        var fakeAuth = new FakeAuthenticationService();
        var fakePerm = new FakeAccountPermissionService();
        var fakeInfo = new FakeAccountInfoService();
        var fakeGroup = new FakeAccountGroupService();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Configuration.AddConfiguration(config);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http1);
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2);
        });

        builder.Services.AddControllers()
            .AddApplicationPart(typeof(AccountController).Assembly);
        builder.Services.AddNpOnGrpc(o => o.EnableUnencrypted = true);
        builder.Services.AddNpOnCors(config);
        builder.Services.AddRateLimiter(CommonProgram.ConfigureDefaultRateLimiter);
        builder.Services.AddNpOnEdgeAuthorization();
        builder.Services.AddNpOnEdgeAuthentication(config);

        builder.Services.AddSingleton<IInterServiceTokenService>(
            new InterServiceTokenService("Sso-V1-Integration-Test-S2S-Key-At-Least-32-Chars!"));
        builder.Services.AddSingleton<IAuthenticationService>(fakeAuth);
        builder.Services.AddSingleton<IAccountPermissionService>(fakePerm);
        builder.Services.AddSingleton<IAccountInfoService>(fakeInfo);
        builder.Services.AddSingleton<IAccountGroupService>(fakeGroup);

        await using WebApplication app = builder.Build();

        app.Services.GetRequiredService<IJwksKeyProvider>().UpdateKeys(issuer.GetPublicSigningKeys());
        ITokenRevocationCache revocationCache = app.Services.GetRequiredService<ITokenRevocationCache>();
        IEdgePermissionEvaluator permissionEvaluator = app.Services.GetRequiredService<IEdgePermissionEvaluator>();
        var subscriber = new EdgeAuthInvalidationSubscriber(revocationCache, permissionEvaluator);

        var snapshot = new EdgeAuthSnapshotModel
        {
            CatalogVersion = 1L,
            GeneratedUtc = DateTime.UtcNow
        };
        await revocationCache.ApplySnapshotAsync(snapshot);
        await permissionEvaluator.ApplyPermissionSnapshotAsync(snapshot);

        // Grant regular user Enable override and revoke admin via Disable override on AccountPermissionCodes.AccountStatusChange
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventId = IndexerMode.CreateGuidV7(),
            EventType = EdgeAuthInvalidationType.PermissionUpdated,
            AccountId = regularUserId.ToString("D"),
            PermissionVersion = 10L,
            CatalogVersion = 1L,
            PermissionOverrides = new Dictionary<string, bool>
            {
                [AccountPermissionCodes.AccountStatusChange] = true
            },
            IsFullAccountOverrideMap = true,
            OccurredUtc = DateTime.UtcNow
        });

        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventId = IndexerMode.CreateGuidV7(),
            EventType = EdgeAuthInvalidationType.PermissionUpdated,
            AccountId = adminUserId.ToString("D"),
            PermissionVersion = 10L,
            CatalogVersion = 1L,
            PermissionOverrides = new Dictionary<string, bool>
            {
                [AccountPermissionCodes.AccountStatusChange] = false
            },
            IsFullAccountOverrideMap = true,
            OccurredUtc = DateTime.UtcNow
        });

        app.UseRouting();
        app.UseCors(Constant.CorsPolicy);
        app.UseTokenValidation();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.UseGrpcServerAuth(
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            protectAllNonAnonymousEndpoints: false);

        app.MapGrpcService<AccountController>();
        app.MapCodeFirstGrpcReflectionService();
        app.UsePermissionValidation();
        app.MapControllers();

        await app.StartAsync();
        try
        {
            string[] addresses = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.ToArray();
            string http1Address = addresses[0];
            string http2Address = addresses[1];

            using var http = new HttpClient { BaseAddress = new Uri(http1Address) };

            // 1. GatewayHealth across /v1, /api/v1, /api/v3 (anonymous)
            foreach (string healthPath in new[]
                     {
                         "/v1/GatewayHealth/ping",
                         "/api/v1/GatewayHealth/ping",
                         "/api/v3/GatewayHealth/ping"
                     })
            {
                HttpResponseMessage healthResp = await http.GetAsync(healthPath);
                Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
                string body = await healthResp.Content.ReadAsStringAsync();
                Assert.Contains("stateless-edge-gateway", body, StringComparison.Ordinal);
            }

            // 2. Anonymous Account Login & Signup across /api, /api/v1, /v1
            var loginPayload = new AccountLoginRequest
            {
                UserName = "alice",
                Password = "Password@123",
                AuthType = EAuthentication.WebApp
            };
            foreach (string loginPath in new[]
                     {
                         "/api/Account/Login",
                         "/api/v1/Account/Login",
                         "/v1/Account/Login"
                     })
            {
                HttpResponseMessage loginResp = await http.PostAsJsonAsync(loginPath, loginPayload);
                Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
                using JsonDocument doc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("status").GetBoolean());
            }

            var signupPayload = new AccountSignupRequest
            {
                UserName = "bob_signup",
                Email = "bob@example.com",
                PhoneNumber = "0912345678",
                Password = "Password@123",
                FullName = "Bob Tester",
                AuthType = EAuthentication.WebApp
            };
            foreach (string signupPath in new[]
                     {
                         "/api/Account/Signup",
                         "/api/v1/Account/Signup",
                         "/v1/Account/Signup"
                     })
            {
                HttpResponseMessage signupResp = await http.PostAsJsonAsync(signupPath, signupPayload);
                Assert.Equal(HttpStatusCode.OK, signupResp.StatusCode);
                using JsonDocument doc = JsonDocument.Parse(await signupResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("status").GetBoolean());
            }

            // 3. RefreshToken across /api/v1 and /v1
            var refreshPayload = new AccountRefreshTokenRequest
            {
                RefreshToken = "refresh-token-123",
                AuthType = EAuthentication.WebApp
            };
            foreach (string refreshPath in new[]
                     {
                         "/api/v1/Account/RefreshToken",
                         "/v1/Account/RefreshToken"
                     })
            {
                using var refreshReq = new HttpRequestMessage(HttpMethod.Post, refreshPath)
                {
                    Content = JsonContent.Create(refreshPayload)
                };
                refreshReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", regularUserJwt.AccessToken);
                HttpResponseMessage refreshResp = await http.SendAsync(refreshReq);
                Assert.Equal(HttpStatusCode.OK, refreshResp.StatusCode);
                using JsonDocument doc = JsonDocument.Parse(await refreshResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("status").GetBoolean());
            }

            // 4. Code-First gRPC via MapGrpcService<AccountController>() works alongside multi-route [Route] attributes!
            using (GrpcChannel grpcChannel = GrpcChannel.ForAddress(http2Address))
            {
                IAccountGrpcController grpcClient = grpcChannel.CreateGrpcService<IAccountGrpcController>();
                CommonApiResponse<AccountLoginResponseWrapper> grpcRes = await grpcClient.Login(loginPayload);
                Assert.NotNull(grpcRes);
                Assert.True(grpcRes.Status);
                Assert.NotNull(grpcRes.Data?.Model?.Token);
            }

            // 5. RBAC overrides (AccountPermissionCodes.AccountStatusChange) across /v1, /api/v1, /api
            var changeStatusPayload = new AccountChangeStatusRequest
            {
                AccountId = targetUserId,
                AccountStatus = EAccountStatus.Locked
            };

            foreach (string statusPath in new[]
                     {
                         "/v1/Account/ChangeAccountStatus",
                         "/api/v1/Account/ChangeAccountStatus",
                         "/api/Account/ChangeAccountStatus"
                     })
            {
                // Unauthenticated -> 401
                HttpResponseMessage unauthResp = await http.PostAsJsonAsync(statusPath, changeStatusPayload);
                Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

                // Regular user with Enable override -> 200 OK
                using var userReq = new HttpRequestMessage(HttpMethod.Post, statusPath)
                {
                    Content = JsonContent.Create(changeStatusPayload)
                };
                userReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", regularUserJwt.AccessToken);
                HttpResponseMessage userResp = await http.SendAsync(userReq);
                Assert.Equal(HttpStatusCode.OK, userResp.StatusCode);
                using JsonDocument doc = JsonDocument.Parse(await userResp.Content.ReadAsStringAsync());
                Assert.True(doc.RootElement.GetProperty("status").GetBoolean());

                // Admin with Disable override -> 403 Forbidden
                using var adminReq = new HttpRequestMessage(HttpMethod.Post, statusPath)
                {
                    Content = JsonContent.Create(changeStatusPayload)
                };
                adminReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", blockedAdminJwt.AccessToken);
                HttpResponseMessage adminResp = await http.SendAsync(adminReq);
                Assert.Equal(HttpStatusCode.Forbidden, adminResp.StatusCode);
            }

            // 6. AccountInfoController also inherits BaseSsoController multi-routes (/v1 & /api/v1)
            foreach (string infoPath in new[]
                     {
                         "/v1/AccountInfo/GetAccountInfo",
                         "/api/v1/AccountInfo/GetAccountInfo"
                     })
            {
                using var infoReq = new HttpRequestMessage(HttpMethod.Post, infoPath);
                infoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", regularUserJwt.AccessToken);
                HttpResponseMessage infoResp = await http.SendAsync(infoReq);
                Assert.Equal(HttpStatusCode.OK, infoResp.StatusCode);
            }

            // 7. Unknown /v1/<unknown> & /api/v1/<unknown> with valid Bearer JWT MUST return 404 (not 401!)
            foreach (string unknownPath in new[]
                     {
                         "/v1/UnknownService/Ping",
                         "/api/v1/UnknownService/Action"
                     })
            {
                using var authedUnknownReq = new HttpRequestMessage(HttpMethod.Get, unknownPath);
                authedUnknownReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", regularUserJwt.AccessToken);
                HttpResponseMessage authedUnknownResp = await http.SendAsync(authedUnknownReq);
                Assert.Equal(HttpStatusCode.NotFound, authedUnknownResp.StatusCode);

                // Without Bearer JWT -> TokenValidationMiddleware fails closed with 401
                HttpResponseMessage unauthedUnknownResp = await http.GetAsync(unknownPath);
                Assert.Equal(HttpStatusCode.Unauthorized, unauthedUnknownResp.StatusCode);
            }

            // 8. gRPC content-type without S2S auth MUST still return 401 Fail-Closed even on /v1/<unknown> with user JWT
            using var h2Client = new HttpClient { BaseAddress = new Uri(http2Address) };
            using var grpcUnknownReq = new HttpRequestMessage(HttpMethod.Post, "/v1/UnknownService/Rpc")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };
            grpcUnknownReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            grpcUnknownReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", regularUserJwt.AccessToken);
            HttpResponseMessage grpcUnknownResp = await h2Client.SendAsync(grpcUnknownReq);
            Assert.Equal(HttpStatusCode.Unauthorized, grpcUnknownResp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private sealed class FakeAuthenticationService : IAuthenticationService
    {
        public Task<CommonResponse<AccountLoginRModel>> Signup(AccountSignupCommand command) =>
            Task.FromResult(new CommonResponse<AccountLoginRModel>
            {
                Status = true,
                Data = new AccountLoginRModel
                {
                    AccountId = IndexerMode.CreateGuidV7(),
                    UserName = command.UserName,
                    Token = "signup-jwt-token",
                    RefreshToken = "signup-refresh-token",
                    SessionId = "signup-sid"
                }
            });

        public Task<CommonResponse<bool>> ChangeAccountStatus(AccountSetStatusCommand command) =>
            Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

        public Task<CommonResponse<bool>> ChangeAccountPassword(AccountChangePasswordCommand command) =>
            Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

        public Task<CommonResponse<AccountLoginRModel>> Login(AccountLoginQuery query) =>
            Task.FromResult(new CommonResponse<AccountLoginRModel>
            {
                Status = true,
                Data = new AccountLoginRModel
                {
                    AccountId = IndexerMode.CreateGuidV7(),
                    UserName = query.UserName ?? "alice",
                    Token = "login-jwt-token",
                    RefreshToken = "login-refresh-token",
                    SessionId = "login-sid"
                }
            });

        public Task<CommonResponse<AccountLoginRModel>> RefreshToken(AccountRefreshTokenQuery query) =>
            Task.FromResult(new CommonResponse<AccountLoginRModel>
            {
                Status = true,
                Data = new AccountLoginRModel
                {
                    AccountId = Guid.TryParse(query.ProcessUId, out Guid parsedId) ? parsedId : Guid.Empty,
                    UserName = "refreshed",
                    Token = "refreshed-jwt-token",
                    RefreshToken = "refreshed-refresh-token",
                    SessionId = query.SessionId ?? string.Empty
                }
            });

        public Task<CommonResponse<AccountLoginRModel>> GetLogonTokenBySessionId(AccountGetLogonInfoBySessionIdQuery query) =>
            Task.FromResult(new CommonResponse<AccountLoginRModel> { Status = false });

        public Task<CommonResponse<bool>> IsValidLogonPermissionExceptionControllers(AccountPermissionExceptionCachingCheckValidQuery query) =>
            Task.FromResult(new CommonResponse<bool> { Status = false });

        public Task<CommonResponse<string>> LogOut(AccountLogoutQuery query) =>
            Task.FromResult(new CommonResponse<string> { Status = true, Data = "ok" });

        public Task<CommonResponse<EdgeAuthSnapshotRModel>> GetEdgeAuthSnapshotAsync(EdgeAuthSnapshotRequest request) =>
            Task.FromResult(new CommonResponse<EdgeAuthSnapshotRModel> { Status = true, Data = new EdgeAuthSnapshotRModel() });
    }

    private sealed class FakeAccountPermissionService : IAccountPermissionService
    {
        public Task<CommonResponse<AccountPermissionExceptionRModel[]?>> AccountPermissionExceptionQuickGetByAccountId(
            AccountPermissionExceptionGetByAccountIdQuery exceptionGetByAccountIdQuery) =>
            Task.FromResult(new CommonResponse<AccountPermissionExceptionRModel[]?> { Status = true, Data = [] });

        public Task<CommonResponse<bool>> SyncPermissionWithController(AccountPermissionControllerAddOrChangeCommand[] command) =>
            Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

        public Task<CommonResponse<bool>> ClearOldControllersVersion(AccountPermissionControllerDeleteByHostCodeAndVersionIdCommand command) =>
            Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

        public Task<CommonResponse<bool>> AddOrChangeAccountPermissionException(AccountPermissionExceptionAddOrChangeCommand[] commands) =>
            Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });

        public Task<CommonResponse<bool>> AddOrChangeManyAccountPermissionException(AccountPermissionExceptionAddOrChangeManyCommand command) =>
            Task.FromResult(new CommonResponse<bool> { Status = true, Data = true });
    }

    private sealed class FakeAccountInfoService : IAccountInfoService
    {
        public Task<CommonResponse<AccountInfoRModel[]?>> AccountInfoGetByAccountIds(AccountInfoGetByAccountIdsQuery query) =>
            Task.FromResult(new CommonResponse<AccountInfoRModel[]?> { Status = true, Data = [] });

        public Task<CommonResponse<AccountInfoRModel?>> AccountInfoGetByAccountId(AccountInfoGetByAccountIdQuery query) =>
            Task.FromResult(new CommonResponse<AccountInfoRModel?>
            {
                Status = true,
                Data = new AccountInfoRModel { AccountId = Guid.Parse(query.AccountId) }
            });

        public Task<CommonResponse> AccountInfoAddOrChange(AccountInfoAddOrChangeCommand command) =>
            Task.FromResult(new CommonResponse { Status = true });

        public Task<CommonResponse> AccountAddressesAddOrChange(AccountAddressAddOrChangeCommand[] commands) =>
            Task.FromResult(new CommonResponse { Status = true });
    }

    private sealed class FakeAccountGroupService : IAccountGroupService
    {
        public Task<CommonResponse> GroupAddOrChange(AccountGroupAddOrChangeCommand command) =>
            Task.FromResult(new CommonResponse { Status = true });

        public Task<CommonResponse> GroupCopy(AccountGroupCopyCommand command) =>
            Task.FromResult(new CommonResponse { Status = true });

        public Task<CommonResponse> Search(AccountGroupSearchQuery query) =>
            Task.FromResult(new CommonResponse { Status = true });

        public Task<CommonResponse> GroupOrMemberDelete(AccountGroupDeleteCommand command) =>
            Task.FromResult(new CommonResponse { Status = true });
    }

    private sealed class TestHostEnvironment(string envName) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "NpOn.Integration.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
