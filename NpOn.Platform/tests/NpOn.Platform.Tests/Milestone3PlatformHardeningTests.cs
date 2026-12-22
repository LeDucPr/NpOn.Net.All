using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.ServiceModel;
using System.Text;
using System.Text.Json;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore;
using NpOn.Security.EdgeSync;
using NpOn.Security.EdgeSync.Services;
using NpOn.Security.Grpc;
using NpOn.Security.Grpc.Interceptors;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using NpOn.Hosting.AspNetCore.Health;

namespace NpOn.Platform.Tests;

public sealed class Milestone3PlatformHardeningTests
{
    private const string TestIssuer = "https://sso.npon.local";
    private const string TestAudience = "npon-api";
    private static readonly JsonWebTokenHandler JwtHandler = new();

    private static (ECDsaSecurityKey PrivateKey, JsonWebKey PublicJwk) CreateEs256Key(string kid)
    {
        ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var priv = new ECDsaSecurityKey(ecdsa) { KeyId = kid };
        var pubOnly = new ECDsaSecurityKey(ECDsa.Create(ecdsa.ExportParameters(includePrivateParameters: false))) { KeyId = kid };
        JsonWebKey jwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(pubOnly);
        jwk.Kid = kid;
        jwk.Use = "sig";
        jwk.Alg = SecurityAlgorithms.EcdsaSha256;
        return (priv, jwk);
    }

    private static string MintJwt(
        SecurityKey signingKey,
        string sub = "acc-1",
        string sid = "sid-1",
        string jti = "jti-1",
        long perm = 0,
        long permVer = 1,
        DateTime? expiresUtc = null)
    {
        DateTime now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = TestIssuer,
            Audience = TestAudience,
            Claims = new Dictionary<string, object>
            {
                [SecurityClaimConstants.SubClaim] = sub,
                [SecurityClaimConstants.SessionIdClaim] = sid,
                [SecurityClaimConstants.JwtIdClaim] = jti,
                [SecurityClaimConstants.PermissionBitmaskClaim] = perm,
                [SecurityClaimConstants.PermissionVersionClaim] = permVer
            },
            IssuedAt = now,
            NotBefore = now.AddMinutes(-1),
            Expires = expiresUtc ?? now.AddMinutes(15),
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.EcdsaSha256)
        };
        return JwtHandler.CreateToken(descriptor);
    }

    private static EdgeSecurityOptions CreateEdgeOptions(int maxRevokedEntries = 100_000) => new()
    {
        Issuer = TestIssuer,
        Audience = TestAudience,
        JwksUri = "https://account.npon.local/.well-known/jwks.json",
        FailClosedOnStoreOutage = true,
        MaxStaleWindowSeconds = 300,
        MaxRevokedEntries = maxRevokedEntries
    };

    private sealed class FixedMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    // --- 1. L1 Cache Atomic Swap, Watermark, Out-of-order Rejection, IsCapacityExceeded & Deleted Overload ---

    [Fact]
    public async Task SemVerLegacyThreeArgOverload_ExistsAsObsoleteDimShim_AndFailsClosedWithoutExplicitOverride()
    {
        MethodInfo? ifaceMethod = typeof(IEdgePermissionEvaluator).GetMethod(
            nameof(IEdgePermissionEvaluator.IsAuthorizedAsync),
            [typeof(string), typeof(string), typeof(long), typeof(CancellationToken)]);
        Assert.NotNull(ifaceMethod);
        Assert.NotNull(ifaceMethod!.GetCustomAttribute<ObsoleteAttribute>());

        IEdgePermissionEvaluator evaluator = new FailClosedEdgePermissionEvaluator();
#pragma warning disable CS0618
        // Fail-closed: zero base/required masks MUST deny when no explicit allow override exists
        Assert.False(await evaluator.IsAuthorizedAsync("acc-legacy", "account.status.change", tokenPermissionVersion: 1));

        // Explicit allow override still works when perm_ver is fresh
        await evaluator.InvalidateAccountAsync(
            "acc-legacy",
            newPermissionVersion: 2,
            overrides: new Dictionary<string, bool> { ["account.status.change"] = true });
        Assert.True(await evaluator.IsAuthorizedAsync("acc-legacy", "account.status.change", tokenPermissionVersion: 2));
        Assert.False(await evaluator.IsAuthorizedAsync("acc-legacy", "account.status.change", tokenPermissionVersion: 1));
#pragma warning restore CS0618
    }

    [Fact]
    public async Task InMemoryTokenRevocationCache_PreservesPushAcrossOlderSnapshot_AndRejectsOutOfOrderSnapshots()
    {
        var cache = new InMemoryTokenRevocationCache(Options.Create(CreateEdgeOptions()));
        DateTime t0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        DateTime t1 = t0.AddSeconds(5);
        DateTime t2 = t0.AddSeconds(10);

        // Hydrate initial snapshot at t1 with SnapshotSequence = 10
        await cache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            SnapshotSequence = 10,
            GeneratedUtc = t1,
            RevokedTokens =
            [
                new RevokedTokenSnapshotItem { SessionOrJwtId = "sid-snap-1", ExpiresUtc = DateTime.UtcNow.AddHours(1) }
            ],
            DisabledAccountIds = ["acc-snap-disabled"]
        });

        Assert.True(await cache.IsRevokedAsync("sid-snap-1"));
        Assert.True(await cache.IsAccountDisabledAsync("acc-snap-disabled"));

        // Push revocation & disablement AFTER t1 (at t2)
        await cache.MarkRevokedAsync("sid-push-newer", DateTimeOffset.UtcNow.AddHours(1), new DateTimeOffset(t2, TimeSpan.Zero));
        await cache.MarkAccountDisabledAsync("acc-push-disabled", true, new DateTimeOffset(t2, TimeSpan.Zero));

        // Older snapshot (t0, SnapshotSequence = 5) arrives out-of-order -> MUST be ignored
        await cache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            SnapshotSequence = 5,
            GeneratedUtc = t0,
            RevokedTokens = [],
            DisabledAccountIds = []
        });

        Assert.True(await cache.IsRevokedAsync("sid-snap-1"));
        Assert.True(await cache.IsRevokedAsync("sid-push-newer"));
        Assert.True(await cache.IsAccountDisabledAsync("acc-snap-disabled"));
        Assert.True(await cache.IsAccountDisabledAsync("acc-push-disabled"));

        // Newer snapshot generated at t1+1s (Sequence=11) arrives AFTER t2 push -> MUST preserve push entries with OccurredUtc >= snapshot.GeneratedUtc
        await cache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            SnapshotSequence = 11,
            GeneratedUtc = t1.AddSeconds(1),
            RevokedTokens =
            [
                new RevokedTokenSnapshotItem { SessionOrJwtId = "sid-snap-2", ExpiresUtc = DateTime.UtcNow.AddHours(1) }
            ],
            DisabledAccountIds = []
        });

        Assert.True(await cache.IsRevokedAsync("sid-snap-2"));
        Assert.True(await cache.IsRevokedAsync("sid-push-newer"));
        Assert.True(await cache.IsAccountDisabledAsync("acc-push-disabled"));
    }

    [Fact]
    public async Task InMemoryTokenRevocationCache_RetainsAllActiveRevocationsAboveMaxEntries_AndTriggersIsCapacityExceededAtHardCeiling()
    {
        var opts = CreateEdgeOptions(maxRevokedEntries: 100);
        var cache = new InMemoryTokenRevocationCache(Options.Create(opts));
        await cache.ApplySnapshotAsync(new EdgeAuthSnapshotModel { GeneratedUtc = DateTime.UtcNow });

        // 150 active entries (> MaxRevokedEntries=100, <= HardCeiling=200): zero truncation, zero unexpired eviction, IsCapacityExceeded == false
        for (int i = 0; i < 150; i++)
        {
            await cache.MarkRevokedAsync($"sid-{i}", DateTimeOffset.UtcNow.AddMinutes(30 + i));
        }

        Assert.False(cache.IsCapacityExceeded);
        Assert.True(await cache.IsRevokedAsync("sid-0"));
        Assert.True(await cache.IsRevokedAsync("sid-149"));

        // Cross hard ceiling (201 > 200) -> IsCapacityExceeded becomes true, all active entries still retained
        for (int i = 150; i < 205; i++)
        {
            await cache.MarkRevokedAsync($"sid-{i}", DateTimeOffset.UtcNow.AddMinutes(30 + i));
        }

        Assert.True(cache.IsCapacityExceeded);
        Assert.True(await cache.IsRevokedAsync("sid-0"));
        Assert.True(await cache.IsRevokedAsync("sid-204"));
    }

    [Fact]
    public async Task FailClosedEdgePermissionEvaluator_OutOfOrderProtection_AndFullVsPartialOverrides()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();
        DateTime t0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        DateTime t1 = t0.AddSeconds(10);
        DateTime t2 = t0.AddSeconds(20);

        // Initial partial overrides at v5, t1
        await evaluator.InvalidateAccountAsync(
            "acc-1",
            newPermissionVersion: 5,
            overrides: new Dictionary<string, bool>
            {
                ["Host.Ctrl.A"] = true,
                ["Host.Ctrl.B"] = false
            },
            occurredUtc: t1,
            isFullAccountOverrideMap: false);

        // Out-of-order lower version (v4) MUST be ignored
        await evaluator.InvalidateAccountAsync(
            "acc-1",
            newPermissionVersion: 4,
            overrides: new Dictionary<string, bool> { ["Host.Ctrl.A"] = false },
            occurredUtc: t2,
            isFullAccountOverrideMap: true);
        Assert.True(await evaluator.IsAuthorizedAsync("acc-1", 0, 1, "Host.Ctrl.A", tokenPermissionVersion: 5));

        // Out-of-order equal version (v5) with older OccurredUtc (t0 < t1) MUST be ignored
        await evaluator.InvalidateAccountAsync(
            "acc-1",
            newPermissionVersion: 5,
            overrides: new Dictionary<string, bool> { ["Host.Ctrl.A"] = false },
            occurredUtc: t0,
            isFullAccountOverrideMap: true);
        Assert.True(await evaluator.IsAuthorizedAsync("acc-1", 0, 1, "Host.Ctrl.A", tokenPermissionVersion: 5));

        // Partial update (IsFullAccountOverrideMap=false) at v6 preserves sibling overrides ("Host.Ctrl.A")
        await evaluator.InvalidateAccountAsync(
            "acc-1",
            newPermissionVersion: 6,
            overrides: new Dictionary<string, bool> { ["Host.Ctrl.C"] = true },
            occurredUtc: t2,
            isFullAccountOverrideMap: false);
        Assert.True(await evaluator.IsAuthorizedAsync("acc-1", 0, 1, "Host.Ctrl.A", tokenPermissionVersion: 6));
        Assert.False(await evaluator.IsAuthorizedAsync("acc-1", 1, 1, "Host.Ctrl.B", tokenPermissionVersion: 6));
        Assert.True(await evaluator.IsAuthorizedAsync("acc-1", 0, 1, "Host.Ctrl.C", tokenPermissionVersion: 6));

        // Full surviving override map (IsFullAccountOverrideMap=true) at v7 replaces cleanly without keeping deleted overrides ("Host.Ctrl.A")
        await evaluator.InvalidateAccountAsync(
            "acc-1",
            newPermissionVersion: 7,
            overrides: new Dictionary<string, bool> { ["Host.Ctrl.C"] = true },
            occurredUtc: t2.AddSeconds(5),
            isFullAccountOverrideMap: true);
        // "Host.Ctrl.A" override was deleted, so base mask 0 now denies
        Assert.False(await evaluator.IsAuthorizedAsync("acc-1", 0, 1, "Host.Ctrl.A", tokenPermissionVersion: 7));
        // "Host.Ctrl.C" survived
        Assert.True(await evaluator.IsAuthorizedAsync("acc-1", 0, 1, "Host.Ctrl.C", tokenPermissionVersion: 7));

        // Older snapshot (GeneratedUtc = t1, item.PermissionVersion = 3) MUST NOT overwrite newer acc-1 v7 state
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 2,
            GeneratedUtc = t1,
            PermissionOverrides =
            [
                new AccountPermissionSnapshotItem
                {
                    AccountId = "acc-1",
                    PermissionVersion = 3,
                    Overrides = new Dictionary<string, bool> { ["Host.Ctrl.A"] = true }
                }
            ]
        });

        Assert.True(await evaluator.IsPermissionVersionStaleAsync("acc-1", tokenPermissionVersion: 6));
        Assert.False(await evaluator.IsPermissionVersionStaleAsync("acc-1", tokenPermissionVersion: 7));
        Assert.False(await evaluator.IsAuthorizedAsync("acc-1", 0, 1, "Host.Ctrl.A", tokenPermissionVersion: 7));
    }

    // --- 2. 401 + WWW-Authenticate on stale perm_ver & 503 on IsCapacityExceeded ---

    [Fact]
    public async Task TokenValidationMiddleware_Returns401WithWwwAuthenticateOnStalePermVer_WithoutPermissionController_And503OnCapacityExceeded()
    {
        (ECDsaSecurityKey esPriv, JsonWebKey esPub) = CreateEs256Key("tok-kid-1");
        EdgeSecurityOptions opts = CreateEdgeOptions(maxRevokedEntries: 100);

        using var jwksProvider = new JwksKeyProvider(new FixedMonitor<EdgeSecurityOptions>(opts));
        jwksProvider.UpdateKeys([esPub]);

        var revocationCache = new InMemoryTokenRevocationCache(Options.Create(opts));
        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 5,
            GeneratedUtc = DateTime.UtcNow
        });

        var evaluator = new FailClosedEdgePermissionEvaluator();
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 5,
            GeneratedUtc = DateTime.UtcNow,
            PermissionOverrides =
            [
                new AccountPermissionSnapshotItem { AccountId = "acc-stale", PermissionVersion = 9 }
            ]
        });

        bool nextCalled = false;
        var middleware = new TokenValidationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            revocationCache,
            Options.Create(opts),
            evaluator);

        ContextService CreateContextService(HttpContext ctx) => new(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = ctx },
            jwksProvider,
            Options.Create(opts));

        // 1. Endpoint WITHOUT [PermissionController] still returns 401 + WWW-Authenticate when perm_ver < CatalogVersion or AccountVersion
        string staleJwt = MintJwt(esPriv, sub: "acc-stale", perm: 1, permVer: 7);
        var staleCtx = new DefaultHttpContext();
        staleCtx.Request.Path = "/api/AccountInfo/GetAccountInfo";
        staleCtx.Request.Headers.Authorization = $"Bearer {staleJwt}";
        await middleware.InvokeAsync(staleCtx, CreateContextService(staleCtx));

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, staleCtx.Response.StatusCode);
        Assert.Equal(
            "Bearer error=\"invalid_token\", error_description=\"permission_version_stale\"",
            staleCtx.Response.Headers[HeaderNames.WWWAuthenticate].ToString());

        // 2. Fresh perm_ver=9 passes
        string freshJwt = MintJwt(esPriv, sub: "acc-stale", perm: 1, permVer: 9);
        var freshCtx = new DefaultHttpContext();
        freshCtx.Request.Path = "/api/AccountInfo/GetAccountInfo";
        freshCtx.Request.Headers.Authorization = $"Bearer {freshJwt}";
        await middleware.InvokeAsync(freshCtx, CreateContextService(freshCtx));

        Assert.True(nextCalled);

        // 3. Exceed hard capacity ceiling -> 503 Service Unavailable
        for (int i = 0; i <= 201; i++)
        {
            await revocationCache.MarkRevokedAsync($"rev-{i}", DateTimeOffset.UtcNow.AddMinutes(30));
        }
        Assert.True(revocationCache.IsCapacityExceeded);

        nextCalled = false;
        var capCtx = new DefaultHttpContext();
        capCtx.Request.Path = "/api/AccountInfo/GetAccountInfo";
        capCtx.Request.Headers.Authorization = $"Bearer {freshJwt}";
        await middleware.InvokeAsync(capCtx, CreateContextService(capCtx));

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, capCtx.Response.StatusCode);
    }

    // --- 3. Split /healthz/live vs /healthz/ready ---

    private sealed class ToggleReadinessCheck(string name, Func<bool> isReady) : IReadinessCheck
    {
        public string Name => name;
        public ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(isReady()
                ? ReadinessCheckResult.Ready(Name)
                : ReadinessCheckResult.Unready(Name, "Store not hydrated"));
    }

    [Fact]
    public async Task HealthEndpoints_SplitLivenessAndReadiness_EnforcesRegisteredReadinessChecks()
    {
        bool readyFlag = false;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddNpOnReadinessCheck(_ => new ToggleReadinessCheck("EdgeAuth", () => readyFlag));

        await using WebApplication app = builder.Build();
        app.MapNpOnHealthEndpoints("TestService");
        await app.StartAsync();

        try
        {
            string address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            // /healthz/live is always 200 even when unready
            using HttpResponseMessage liveResp = await client.GetAsync("/healthz/live");
            Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);

            // /healthz stays 200
            using HttpResponseMessage healthResp = await client.GetAsync("/healthz");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

            // /healthz/ready returns 503 when check is false
            using HttpResponseMessage unreadyResp = await client.GetAsync("/healthz/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unreadyResp.StatusCode);

            // Flip readiness -> /healthz/ready returns 200
            readyFlag = true;
            using HttpResponseMessage readyResp = await client.GetAsync("/healthz/ready");
            Assert.Equal(HttpStatusCode.OK, readyResp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // --- 4. PermissionControllerCodeFormatter ---

    private sealed class AccountController : ControllerBase
    {
        public void Login() { }
    }

    private sealed class AccountPermissionService
    {
        public void AddOrChangeAccountPermissionException() { }
    }

    [Fact]
    public void PermissionControllerCodeFormatter_FormatsMvcAndGrpcDeterministically()
    {
        string asmName = typeof(AccountController).Assembly.GetName().Name!;

        Assert.Equal(
            $"{asmName}.Account.Login",
            PermissionControllerCodeFormatter.Format(typeof(AccountController), "Login"));

        Assert.Equal(
            $"{asmName}.AccountPermissionService.AddOrChangeAccountPermissionException",
            PermissionControllerCodeFormatter.Format(typeof(AccountPermissionService), "AddOrChangeAccountPermissionException"));

        var cad = new ControllerActionDescriptor
        {
            ControllerTypeInfo = typeof(AccountController).GetTypeInfo(),
            MethodInfo = typeof(AccountController).GetMethod(nameof(AccountController.Login))!,
            RouteValues = new Dictionary<string, string?>
            {
                ["controller"] = "Account",
                ["action"] = "Login"
            }
        };
        Assert.Equal($"{asmName}.Account.Login", PermissionControllerCodeFormatter.Format(cad));

        var ctxService = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor(),
            new JwksKeyProvider(),
            Options.Create(CreateEdgeOptions()));
        Assert.Equal($"{asmName}.Account.Login", ctxService.GenControllerCodeFormula(asmName, "AccountController", "Login"));
    }

    // --- 5. GrpcPermissionAuthorizationInterceptor Loopback End-to-End ---

    [ServiceContract]
    public interface ITestProtectedGrpcService
    {
        [OperationContract]
        Task<CommonResponse<string>> AnonymousPing();

        [OperationContract]
        Task<CommonResponse<string>> InternalSync();

        [OperationContract]
        Task<CommonResponse<string>> ProtectedAdminOp();

        [OperationContract]
        Task<CommonResponse<string>> AuthenticatedOnlyOp();
    }

    public sealed class TestProtectedGrpcService : ITestProtectedGrpcService
    {
        [AllowAnonymous]
        public Task<CommonResponse<string>> AnonymousPing()
        {
            var r = new CommonResponse<string> { Data = "pong" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        [InterServiceOnly]
        public Task<CommonResponse<string>> InternalSync()
        {
            var r = new CommonResponse<string> { Data = "internal-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        [PermissionController(2L)]
        [PermissionRequired("Admin", 4L)]
        public Task<CommonResponse<string>> ProtectedAdminOp()
        {
            var r = new CommonResponse<string> { Data = "admin-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        public Task<CommonResponse<string>> AuthenticatedOnlyOp()
        {
            var r = new CommonResponse<string> { Data = "auth-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }
    }

    [Fact]
    public async Task GrpcPermissionAuthorizationInterceptor_EnforcesAnonymousInterServiceStaleAndBitmaskPolicies()
    {
        (ECDsaSecurityKey esPriv, JsonWebKey esPub) = CreateEs256Key("grpc-kid-1");
        EdgeSecurityOptions edgeOpts = CreateEdgeOptions();
        var tokenService = new InterServiceTokenService("Strong-Grpc-Test-Secret-Key-At-Least-32-Chars!");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2);
        });

        builder.Services.AddNpOnGrpc(o => o.EnableUnencrypted = true);
        builder.Services.AddSingleton<IInterServiceTokenService>(tokenService);
        builder.Services.AddNpOnGrpcAuthorization(configure: o =>
        {
            o.Issuer = TestIssuer;
            o.Audience = TestAudience;
            o.FailClosedOnStoreOutage = true;
            o.MaxRevokedEntries = 100;
        });

        await using WebApplication app = builder.Build();

        app.Services.GetRequiredService<IJwksKeyProvider>().UpdateKeys([esPub]);
        ITokenRevocationCache revocationCache = app.Services.GetRequiredService<ITokenRevocationCache>();
        IEdgePermissionEvaluator evaluator = app.Services.GetRequiredService<IEdgePermissionEvaluator>();

        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 3,
            GeneratedUtc = DateTime.UtcNow
        });
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 3,
            GeneratedUtc = DateTime.UtcNow
        });

        app.UseRouting();
        app.UseGrpcServerAuth(
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            protectAllNonAnonymousEndpoints: true);
        app.MapGrpcService<TestProtectedGrpcService>();

        await app.StartAsync();

        try
        {
            string address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();

            AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
            using GrpcChannel channel = GrpcChannel.ForAddress(address);
            ITestProtectedGrpcService client = channel.CreateGrpcService<ITestProtectedGrpcService>();

            Metadata S2sHeaders(string? userBearer = null)
            {
                var m = new Metadata
                {
                    { DefaultHeaderConstant.GrpcInterServiceAuthToken, tokenService.GenerateToken("SSO") },
                    { DefaultHeaderConstant.GrpcInterServiceServiceName, "SSO" }
                };
                if (!string.IsNullOrEmpty(userBearer))
                    m.Add("authorization", $"Bearer {userBearer}");
                return m;
            }

            // 1. [AllowAnonymous] works even without user JWT (note: GrpcServerAuthMiddleware runs first and allows [AllowAnonymous])
            var anonResp = await client.AnonymousPing();
            Assert.True(anonResp.Status);
            Assert.Equal("pong", anonResp.Data);

            // 2. [InterServiceOnly] succeeds with S2S auth EVEN WHEN forwarded user Authorization header is expired/invalid!
            string expiredJwt = MintJwt(esPriv, expiresUtc: DateTime.UtcNow.AddMinutes(-10));
            var internalCall = channel.CreateGrpcService<ITestProtectedGrpcService>();
            var internalResp = await new CallInvokerInterceptorWrapper(channel, S2sHeaders(expiredJwt))
                .InvokeAsync(c => c.InternalSync());
            Assert.True(internalResp.Status);
            Assert.Equal("internal-ok", internalResp.Data);

            // 3. Protected RPC without user Bearer token -> StatusCode.Unauthenticated
            RpcException missingAuthEx = await Assert.ThrowsAsync<RpcException>(() =>
                new CallInvokerInterceptorWrapper(channel, S2sHeaders()).InvokeAsync(c => c.ProtectedAdminOp()));
            Assert.Equal(StatusCode.Unauthenticated, missingAuthEx.StatusCode);

            // 4. Stale perm_ver (< 3) -> StatusCode.Unauthenticated + www-authenticate trailer
            string staleJwt = MintJwt(esPriv, sub: "acc-grpc", perm: 6, permVer: 2);
            RpcException staleEx = await Assert.ThrowsAsync<RpcException>(() =>
                new CallInvokerInterceptorWrapper(channel, S2sHeaders(staleJwt)).InvokeAsync(c => c.AuthenticatedOnlyOp()));
            Assert.Equal(StatusCode.Unauthenticated, staleEx.StatusCode);
            Assert.Contains("permission_version_stale", staleEx.Trailers.GetValue("www-authenticate") ?? string.Empty);

            // 5. Insufficient bitmask (perm=2, missing required 4) -> StatusCode.PermissionDenied
            string insufficientJwt = MintJwt(esPriv, sub: "acc-grpc", perm: 2, permVer: 3);
            RpcException deniedEx = await Assert.ThrowsAsync<RpcException>(() =>
                new CallInvokerInterceptorWrapper(channel, S2sHeaders(insufficientJwt)).InvokeAsync(c => c.ProtectedAdminOp()));
            Assert.Equal(StatusCode.PermissionDenied, deniedEx.StatusCode);

            // 6. Matching bitmask (2 | 4 = 6) -> OK
            string okJwt = MintJwt(esPriv, sub: "acc-grpc", perm: 6, permVer: 3);
            var okResp = await new CallInvokerInterceptorWrapper(channel, S2sHeaders(okJwt))
                .InvokeAsync(c => c.ProtectedAdminOp());
            Assert.True(okResp.Status);
            Assert.Equal("admin-ok", okResp.Data);

            // 7. Verify authenticated-only succeeds before capacity exceed, then Capacity exceeded -> StatusCode.Unavailable
            var authOnlyResp = await new CallInvokerInterceptorWrapper(channel, S2sHeaders(okJwt))
                .InvokeAsync(c => c.AuthenticatedOnlyOp());
            Assert.True(authOnlyResp.Status);

            int maxRevoked = app.Services.GetRequiredService<IOptions<EdgeSecurityOptions>>().Value.MaxRevokedEntries;
            for (int i = 0; i <= maxRevoked * 2 + 1; i++)
            {
                await revocationCache.MarkRevokedAsync($"cap-rev-{i}", DateTimeOffset.UtcNow.AddMinutes(30));
            }
            Assert.True(revocationCache.IsCapacityExceeded);

            RpcException unavailableEx = await Assert.ThrowsAsync<RpcException>(() =>
                new CallInvokerInterceptorWrapper(channel, S2sHeaders(okJwt)).InvokeAsync(c => c.AuthenticatedOnlyOp()));
            Assert.Equal(StatusCode.Unavailable, unavailableEx.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private sealed class CallInvokerInterceptorWrapper(GrpcChannel channel, Metadata headers)
    {
        public Task<T> InvokeAsync<T>(Func<ITestProtectedGrpcService, Task<T>> call)
        {
            CallInvoker invoker = channel.CreateCallInvoker().Intercept(metadata =>
            {
                foreach (Metadata.Entry entry in headers)
                    metadata.Add(entry);
                return metadata;
            });
            return call(invoker.CreateGrpcService<ITestProtectedGrpcService>());
        }
    }

    // --- 6. InterServiceHttpDelegatingHandler + EdgeAuthSyncHostedService ---

    [Fact]
    public async Task EdgeAuthSyncHostedService_NoOpsWhenUnconfigured_AndHydratesOverInterServiceJwtHttpClient()
    {
        var tokenService = new InterServiceTokenService("Strong-Http-Sync-Secret-Key-At-Least-32-Chars!");

        // Server hosting /internal/edge-auth-snapshot protected by GrpcServerAuthMiddleware (Jwt mode)
        var serverBuilder = WebApplication.CreateBuilder();
        serverBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        serverBuilder.Services.AddSingleton<IInterServiceTokenService>(tokenService);
        await using WebApplication server = serverBuilder.Build();

        server.UseGrpcServerAuth(
            requireAuth: true,
            authMode: EInterServiceAuthMode.Jwt,
            allowedIdentities: ["SSO"],
            protectAllNonAnonymousEndpoints: true);

        server.MapGet("/internal/edge-auth-snapshot", () => Results.Ok(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 42,
            SnapshotSequence = 99,
            DisabledAccountIds = ["acc-http-disabled"],
            RevokedTokens =
            [
                new RevokedTokenSnapshotItem { SessionOrJwtId = "sid-http-revoked", ExpiresUtc = DateTime.UtcNow.AddHours(1) }
            ],
            GeneratedUtc = DateTime.UtcNow
        }));

        await server.StartAsync();

        try
        {
            string baseAddr = server.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();

            // 1. Unconfigured EdgeAuthSyncHostedService no-ops cleanly
            var emptyServices = new ServiceCollection();
            emptyServices.AddNpOnEdgeAuthSync();
            using ServiceProvider emptySp = emptyServices.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });
            var noopHosted = emptySp.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
                .OfType<EdgeAuthSyncHostedService>()
                .Single();
            await noopHosted.StartAsync(CancellationToken.None);
            Assert.False(await noopHosted.SyncSnapshotOnceAsync());
            await noopHosted.StopAsync(CancellationToken.None);

            // 2. Configured SnapshotUri hydrates via InterServiceHttpDelegatingHandler (Jwt S2S headers)
            var clientServices = new ServiceCollection();
            clientServices.AddSingleton<IInterServiceTokenService>(tokenService);
            clientServices.Configure<InterServiceAuthOptions>(o =>
            {
                o.AuthMode = EInterServiceAuthMode.Jwt;
                o.ServiceName = "SSO";
            });
            clientServices.AddNpOnInterServiceHttpClient(HttpEdgeAuthSnapshotClient.HttpClientName);
            clientServices.AddNpOnEdgeAuthSync(configure: o =>
            {
                o.SnapshotUri = $"{baseAddr}/internal/edge-auth-snapshot";
            });

            using ServiceProvider clientSp = clientServices.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            var syncSvc = clientSp.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
                .OfType<EdgeAuthSyncHostedService>()
                .Single();

            Assert.True(await syncSvc.SyncSnapshotOnceAsync());
            var cache = clientSp.GetRequiredService<ITokenRevocationCache>();
            var eval = clientSp.GetRequiredService<IEdgePermissionEvaluator>();
            Assert.True(cache.IsHydrated);
            Assert.True(await cache.IsRevokedAsync("sid-http-revoked"));
            Assert.True(await cache.IsAccountDisabledAsync("acc-http-disabled"));
            Assert.Equal(42L, eval.CatalogVersion);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task InterServiceHttpDelegatingHandler_SupportsMtlsLoopback()
    {
        string dir = Path.Combine(Path.GetTempPath(), "NpOnHttpMtlsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string caCrt = Path.Combine(dir, "ca.crt");
            string clientPfx = Path.Combine(dir, "sso-client.pfx");
            string serverPfx = Path.Combine(dir, "account-server.pfx");
            const string pwd = "Test_Cert_Password";

            var generator = new CertificateGenerator(NullLogger<CertificateGenerator>.Instance, dir);
            using X509Certificate2 caCert = generator.GenerateCACertificate("NpOn-InterService-CA", 365);
            using X509Certificate2 clientCert = generator.GenerateClientCertificate("SSO", caCert, 90);
            using X509Certificate2 serverCert = generator.GenerateServerCertificate("AccountService", caCert, 90);

            generator.SaveCertificate(caCert, caCrt);
            generator.SaveCertificate(clientCert, clientPfx, pwd);
            generator.SaveCertificate(serverCert, serverPfx, pwd);

            var certService = new InterServiceCertificateService(
                clientPfx, pwd, serverPfx, pwd, caCrt,
                NullLogger<InterServiceCertificateService>.Instance,
                allowedIdentities: ["SSO"]);

            var serverBuilder = WebApplication.CreateBuilder();
            serverBuilder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, 0, o =>
                {
                    o.Protocols = HttpProtocols.Http2;
                    o.UseHttps(https =>
                    {
                        https.ServerCertificate = certService.GetServerCertificate();
                        https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                        https.AllowAnyClientCertificate();
                    });
                });
            });
            serverBuilder.Services.AddSingleton<IInterServiceCertificateService>(certService);

            await using WebApplication server = serverBuilder.Build();
            server.UseGrpcServerAuth(
                requireAuth: true,
                authMode: EInterServiceAuthMode.Mtls,
                allowedIdentities: ["SSO"],
                protectAllNonAnonymousEndpoints: true);
            server.MapPost("/internal/permission-catalog/sync", (HttpContext ctx) =>
                Results.Ok($"{ctx.Items[GrpcAuthHttpContextKeys.AuthMethod]}:{ctx.Items[GrpcAuthHttpContextKeys.ServiceName]}"));

            await server.StartAsync();

            try
            {
                string addr = server.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.First();

                var clientServices = new ServiceCollection();
                clientServices.AddSingleton<IInterServiceCertificateService>(certService);
                clientServices.Configure<InterServiceAuthOptions>(o =>
                {
                    o.AuthMode = EInterServiceAuthMode.Mtls;
                    o.ServiceName = "SSO";
                });
                clientServices.AddNpOnInterServiceHttpClient("mtls-test");

                using ServiceProvider clientSp = clientServices.BuildServiceProvider();
                HttpClient httpClient = clientSp.GetRequiredService<IHttpClientFactory>().CreateClient("mtls-test");

                using HttpResponseMessage resp = await httpClient.PostAsJsonAsync(
                    $"{addr}/internal/permission-catalog/sync",
                    new PermissionCatalogSyncBatch { HostCode = "NpOn.SSO" });

                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Contains("mTLS:SSO", await resp.Content.ReadAsStringAsync());
            }
            finally
            {
                await server.StopAsync();
            }
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    // --- 7. PermissionCatalogSyncService Sorted Content-Hash Determinism ---

    [Fact]
    public void PermissionCatalogSyncService_ProducesDeterministicSortedContentHashAndRfc4122V5VersionId()
    {
        var syncService = new PermissionCatalogSyncService();

        PermissionCatalogSyncBatch batch1 = syncService.BuildCatalogBatch(
            "NpOn.TestHost",
            typeof(Milestone3PlatformHardeningTests).Assembly);
        PermissionCatalogSyncBatch batch2 = syncService.BuildCatalogBatch(
            "NpOn.TestHost",
            typeof(Milestone3PlatformHardeningTests).Assembly);

        Assert.NotEmpty(batch1.Entries);
        Assert.Equal(batch1.VersionId, batch2.VersionId);
        Assert.Equal(5, batch1.VersionId.Version);

        // Must be sorted canonically by Code (StringComparer.Ordinal)
        string[] codes = batch1.Entries.Select(static e => e.Code).ToArray();
        string[] sortedCodes = codes.OrderBy(static c => c, StringComparer.Ordinal).ToArray();
        Assert.Equal(sortedCodes, codes);

        // Must include TestProtectedGrpcService.ProtectedAdminOp and exclude [AllowAnonymous] & [InterServiceOnly]
        string protectedCode = "NpOn.TestHost.TestProtectedGrpcService.ProtectedAdminOp";
        Assert.Contains(batch1.Entries, e => e.Code == protectedCode && e.Permission == 2L && e.RequiredPermission == 4L && e.Description == "Admin");
        Assert.DoesNotContain(batch1.Entries, e => e.Code.EndsWith(".AnonymousPing", StringComparison.Ordinal));
        Assert.DoesNotContain(batch1.Entries, e => e.Code.EndsWith(".InternalSync", StringComparison.Ordinal));

        // Order-independent hash determinism for PermissionCatalogSyncService.ComputeDeterministicVersionId
        PermissionCatalogEntry entryA = new()
        {
            HostCode = "NpOn.AccountService",
            Code = "NpOn.AccountService.AuthenticationService.ChangeAccountStatus",
            Permission = 3,
            RequiredPermission = 3,
            Description = "Admin"
        };
        PermissionCatalogEntry entryB = new()
        {
            HostCode = "NpOn.AccountService",
            Code = "NpOn.AccountService.AccountInfoService.AccountInfoGetByAccountId",
            Permission = 67,
            RequiredPermission = 0,
            Description = "Self"
        };

        Guid vForward = PermissionCatalogSyncService.ComputeDeterministicVersionId([entryA, entryB]);
        Guid vReverse = PermissionCatalogSyncService.ComputeDeterministicVersionId([entryB, entryA]);
        Assert.Equal(vForward, vReverse);
        Assert.Equal(5, vForward.Version);

        // Modifying bitmask or description changes deterministic version_id
        Guid vBitmaskChanged = PermissionCatalogSyncService.ComputeDeterministicVersionId([entryA with { RequiredPermission = 1 }, entryB]);
        Assert.NotEqual(vForward, vBitmaskChanged);

        Guid vDescChanged = PermissionCatalogSyncService.ComputeDeterministicVersionId([entryA with { Description = "Updated" }, entryB]);
        Assert.NotEqual(vForward, vDescChanged);
    }

    [Fact]
    public void DiExtensions_AddGrpcAuthEdgeSyncAndCatalogSync_PassValidateScopesAndValidateOnBuild()
    {
        var services = new ServiceCollection();
        services.AddNpOnGrpc();
        services.AddNpOnGrpcAuthorization();
        services.AddNpOnEdgeAuthSync();
        services.AddNpOnPermissionCatalogSync();

        using ServiceProvider sp = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        Assert.NotNull(sp.GetRequiredService<GrpcPermissionAuthorizationInterceptor>());
        Assert.NotNull(sp.GetRequiredService<IEdgeAuthSnapshotClient>());
        Assert.NotNull(sp.GetRequiredService<IPermissionCatalogSyncTransport>());
        Assert.NotNull(sp.GetRequiredService<PermissionCatalogSyncService>());
    }

    // --- 8. Gate 2 Regression Tests ---

    [Fact]
    public async Task FailClosedEdgePermissionEvaluator_ApplySnapshotOmittingAccount_RetainsBumpedAccountVersionGreaterThanCatalogVersion()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();
        DateTime pushOccurredUtc = new(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);
        DateTime snapshotGeneratedUtc = pushOccurredUtc.AddMilliseconds(50);

        // Account gets bumped to PermissionVersion=10 (e.g., via push or prior heal)
        await evaluator.InvalidateAccountAsync(
            "acc-bumped",
            newPermissionVersion: 10,
            overrides: null,
            occurredUtc: pushOccurredUtc,
            isFullAccountOverrideMap: false);

        Assert.True(await evaluator.IsPermissionVersionStaleAsync("acc-bumped", tokenPermissionVersion: 5));

        // Snapshot arrives with slightly newer GeneratedUtc (+50ms clock skew) and CatalogVersion=2,
        // omitting "acc-bumped" from PermissionOverrides.
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 2,
            GeneratedUtc = snapshotGeneratedUtc,
            PermissionOverrides = []
        });

        // "acc-bumped" (PermissionVersion=10 > CatalogVersion=2) MUST be retained, so perm_ver=5 stays stale!
        Assert.True(await evaluator.IsPermissionVersionStaleAsync("acc-bumped", tokenPermissionVersion: 5));
        Assert.True(await evaluator.IsPermissionVersionStaleAsync("acc-bumped", tokenPermissionVersion: 9));
        Assert.False(await evaluator.IsPermissionVersionStaleAsync("acc-bumped", tokenPermissionVersion: 10));
    }

    [Fact]
    public async Task UseTokenValidation_BeforeUseAuthenticationAndUseAuthorization_Returns503OnUnhydratedOrEmptyJwks_AndAllowsHealthProbes()
    {
        (ECDsaSecurityKey esPriv, JsonWebKey esPub) = CreateEs256Key("preauth-kid-1");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddNpOnEdgeAuthorization();
        builder.Services.AddNpOnEdgeAuthentication(configure: o =>
        {
            o.Issuer = TestIssuer;
            o.Audience = TestAudience;
            o.JwksUri = "http://127.0.0.1:1/.well-known/jwks.json";
            o.JwksRequestTimeoutSeconds = 1;
            o.FailClosedOnStoreOutage = true;
            // Clear AnonymousPathPrefixes to verify /healthz defense-in-depth + .AllowAnonymous()
            o.AnonymousPathPrefixes = [];
        });

        await using WebApplication app = builder.Build();

        app.UseRouting();
        app.UseTokenValidation();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapGet("/api/protected", () => Results.Ok("ok")).RequireAuthorization();
        app.MapNpOnHealthEndpoints("PreAuthProbeService");

        await app.StartAsync();

        try
        {
            string addr = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();

            using var client = new HttpClient { BaseAddress = new Uri(addr) };
            string validToken = MintJwt(esPriv, sub: "acc-preauth", perm: 1, permVer: 1);

            // Health endpoints MUST always return 200 even when store is unhydrated & AnonymousPathPrefixes is empty
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz/live")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz/ready")).StatusCode);

            // 1. Unhydrated revocation store + Bearer token on [Authorize] endpoint -> 503 (NOT 401!)
            using (var req1 = new HttpRequestMessage(HttpMethod.Get, "/api/protected"))
            {
                req1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validToken);
                using HttpResponseMessage resp1 = await client.SendAsync(req1);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, resp1.StatusCode);
            }

            // 2. Hydrated revocation store, but EMPTY JWKS -> 503 (NOT 401!)
            ITokenRevocationCache revocationCache = app.Services.GetRequiredService<ITokenRevocationCache>();
            await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
            {
                CatalogVersion = 1,
                GeneratedUtc = DateTime.UtcNow
            });

            using (var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/protected"))
            {
                req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validToken);
                using HttpResponseMessage resp2 = await client.SendAsync(req2);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, resp2.StatusCode);
            }

            // 3. Populate JWKS -> valid Bearer token succeeds with 200 OK
            app.Services.GetRequiredService<IJwksKeyProvider>().UpdateKeys([esPub]);
            using (var req3 = new HttpRequestMessage(HttpMethod.Get, "/api/protected"))
            {
                req3.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validToken);
                using HttpResponseMessage resp3 = await client.SendAsync(req3);
                Assert.Equal(HttpStatusCode.OK, resp3.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
