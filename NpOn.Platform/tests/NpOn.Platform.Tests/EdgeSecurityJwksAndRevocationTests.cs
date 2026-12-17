using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf;

namespace NpOn.Platform.Tests;

public sealed class EdgeSecurityJwksAndRevocationTests
{
    private const string TestIssuer = "https://sso.npon.local";
    private const string TestAudience = "npon-api";
    private const string TestJwksUri = "https://account.npon.local/.well-known/jwks.json";
    private static readonly JsonWebTokenHandler JwtHandler = new();

    private sealed class DummyEdgeController;

    private sealed class StubJwksHttpHandler : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Responder { get; set; } =
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return await Responder(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class FixedMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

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

    private static (RsaSecurityKey PrivateKey, JsonWebKey PublicJwk) CreateRs256Key(string kid)
    {
        RSA rsa = RSA.Create(2048);
        var priv = new RsaSecurityKey(rsa) { KeyId = kid };
        var pubOnly = new RsaSecurityKey(rsa.ExportParameters(includePrivateParameters: false)) { KeyId = kid };
        JsonWebKey jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(pubOnly);
        jwk.Kid = kid;
        jwk.Use = "sig";
        jwk.Alg = SecurityAlgorithms.RsaSha256;
        return (priv, jwk);
    }

    private static string SerializeJwks(params JsonWebKey[] keys)
    {
        var payload = new
        {
            keys = keys.Select(k => new
            {
                kty = k.Kty,
                use = k.Use,
                kid = k.Kid,
                alg = k.Alg,
                crv = k.Crv,
                x = k.X,
                y = k.Y,
                n = k.N,
                e = k.E
            })
        };
        return JsonSerializer.Serialize(payload);
    }

    private static string MintV3Jwt(
        SecurityKey signingKey,
        string algorithm,
        string? sub = "acc-100",
        string? sid = "sid-100",
        string? jti = "jti-100",
        long perm = 3,
        long? permVer = 1,
        string issuer = TestIssuer,
        string audience = TestAudience,
        DateTime? expiresUtc = null)
    {
        var claims = new Dictionary<string, object>();
        if (sub is not null) claims[SecurityClaimConstants.SubClaim] = sub;
        if (sid is not null) claims[SecurityClaimConstants.SessionIdClaim] = sid;
        if (jti is not null) claims[SecurityClaimConstants.JwtIdClaim] = jti;
        claims[SecurityClaimConstants.PermissionBitmaskClaim] = perm;
        if (permVer.HasValue) claims[SecurityClaimConstants.PermissionVersionClaim] = permVer.Value;
        claims[SecurityClaimConstants.UniqueNameClaim] = "alice";

        DateTime now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = now,
            NotBefore = now.AddMinutes(-1),
            Expires = expiresUtc ?? now.AddMinutes(15),
            SigningCredentials = new SigningCredentials(signingKey, algorithm)
        };

        return JwtHandler.CreateToken(descriptor);
    }

    private static EdgeSecurityOptions CreateDefaultEdgeOptions(
        int cooldownSeconds = 1,
        int overlapSeconds = 1800,
        int maxStaleSeconds = 300,
        bool failClosed = true) =>
        new()
        {
            Issuer = TestIssuer,
            Audience = TestAudience,
            JwksUri = TestJwksUri,
            FailClosedOnStoreOutage = failClosed,
            MaxStaleWindowSeconds = maxStaleSeconds,
            JwksRefreshIntervalSeconds = 300,
            JwksRefreshCooldownSeconds = cooldownSeconds,
            KeyOverlapRetentionSeconds = overlapSeconds
        };

    [Fact]
    public async Task JwksKeyProvider_VerifiesEs256AndRs256_AndRejectsHs256SymmetricTokens()
    {
        (ECDsaSecurityKey esPriv, JsonWebKey esPub) = CreateEs256Key("es-kid-1");
        (RsaSecurityKey rsPriv, JsonWebKey rsPub) = CreateRs256Key("rs-kid-1");

        var handler = new StubJwksHttpHandler
        {
            Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SerializeJwks(esPub, rsPub), Encoding.UTF8, "application/json")
            })
        };

        EdgeSecurityOptions opts = CreateDefaultEdgeOptions();
        using var jwksProvider = new JwksKeyProvider(
            new FixedMonitor<EdgeSecurityOptions>(opts),
            httpClientFactory: null,
            NullLogger<JwksKeyProvider>.Instance,
            customHandler: handler);

        var ctxService = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor(),
            jwksProvider,
            Options.Create(opts));

        string esToken = MintV3Jwt(esPriv, SecurityAlgorithms.EcdsaSha256);
        string rsToken = MintV3Jwt(rsPriv, SecurityAlgorithms.RsaSha256);

        (bool esOk, ClaimsPrincipal? esPrincipal) = await ctxService.ValidateTokenAsync(esToken);
        Assert.True(esOk);
        Assert.Equal("acc-100", esPrincipal?.FindFirst(SecurityClaimConstants.SubClaim)?.Value);

        (bool rsOk, ClaimsPrincipal? rsPrincipal) = await ctxService.ValidateTokenAsync(rsToken);
        Assert.True(rsOk);
        Assert.Equal("acc-100", rsPrincipal?.FindFirst(SecurityClaimConstants.SubClaim)?.Value);

        // Legacy HS256 symmetric token MUST be rejected
        var hsKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("Legacy-Symmetric-Secret-Key-Must-Fail-32+Chars!"));
        string hsToken = MintV3Jwt(hsKey, SecurityAlgorithms.HmacSha256);
        (bool hsOk, _) = await ctxService.ValidateTokenAsync(hsToken);
        Assert.False(hsOk);
    }

    [Fact]
    public async Task JwksKeyProvider_SingleFlightCoalescing_OverlapRetention_AndLastKnownGoodFallback()
    {
        (ECDsaSecurityKey esPriv1, JsonWebKey esPub1) = CreateEs256Key("kid-1");
        (ECDsaSecurityKey esPriv2, JsonWebKey esPub2) = CreateEs256Key("kid-2");

        string currentJson = SerializeJwks(esPub1);
        bool returnError = false;
        var fetchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new StubJwksHttpHandler
        {
            Responder = async (_, _) =>
            {
                await fetchGate.Task.ConfigureAwait(false);
                if (returnError)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(currentJson, Encoding.UTF8, "application/json")
                };
            }
        };

        EdgeSecurityOptions opts = CreateDefaultEdgeOptions(cooldownSeconds: 1, overlapSeconds: 1800);
        using var jwksProvider = new JwksKeyProvider(
            new FixedMonitor<EdgeSecurityOptions>(opts),
            httpClientFactory: null,
            NullLogger<JwksKeyProvider>.Instance,
            customHandler: handler);

        // 1. 16 concurrent unknown-kid callers must coalesce into 1 HTTP fetch
        Task<IReadOnlyCollection<SecurityKey>>[] initialTasks = Enumerable.Range(0, 16)
            .Select(_ => jwksProvider.GetSigningKeysAsync("kid-1").AsTask())
            .ToArray();

        fetchGate.SetResult();
        IReadOnlyCollection<SecurityKey>[] results = await Task.WhenAll(initialTasks);
        Assert.Equal(1, handler.CallCount);
        Assert.All(results, keys => Assert.Contains(keys, k => k.KeyId == "kid-1"));

        // 2. Rotate JWKS to kid-2 only; after cooldown, unknown kid-2 triggers single-flight refresh while retaining kid-1 for overlap
        await Task.Delay(1100);
        currentJson = SerializeJwks(esPub2);
        var rotatedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Responder = async (_, _) =>
        {
            await rotatedGate.Task.ConfigureAwait(false);
            if (returnError)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(currentJson, Encoding.UTF8, "application/json")
            };
        };

        Task<IReadOnlyCollection<SecurityKey>>[] rotateTasks = Enumerable.Range(0, 8)
            .Select(_ => jwksProvider.GetSigningKeysAsync("kid-2").AsTask())
            .ToArray();
        rotatedGate.SetResult();
        IReadOnlyCollection<SecurityKey>[] rotatedResults = await Task.WhenAll(rotateTasks);

        Assert.Equal(2, handler.CallCount);
        Assert.Contains(rotatedResults[0], k => k.KeyId == "kid-1");
        Assert.Contains(rotatedResults[0], k => k.KeyId == "kid-2");

        var ctxService = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor(),
            jwksProvider,
            Options.Create(opts));
        Assert.True((await ctxService.ValidateTokenAsync(MintV3Jwt(esPriv1, SecurityAlgorithms.EcdsaSha256))).IsValid);
        Assert.True((await ctxService.ValidateTokenAsync(MintV3Jwt(esPriv2, SecurityAlgorithms.EcdsaSha256))).IsValid);

        // 3. Transient JWKS endpoint outage preserves last-known-good keys
        await Task.Delay(1100);
        returnError = true;
        IReadOnlyCollection<SecurityKey> afterOutageKeys = await jwksProvider.GetSigningKeysAsync("kid-unknown-3");
        Assert.Contains(afterOutageKeys, k => k.KeyId == "kid-1");
        Assert.Contains(afterOutageKeys, k => k.KeyId == "kid-2");
    }

    [Fact]
    public async Task TokenValidationMiddleware_FailClosed_Enforces401OnMissingInvalidRevoked_And503OnUnhydratedOrStale()
    {
        (ECDsaSecurityKey esPriv, JsonWebKey esPub) = CreateEs256Key("edge-kid-1");
        EdgeSecurityOptions opts = CreateDefaultEdgeOptions(maxStaleSeconds: 2, failClosed: true);

        using var jwksProvider = new JwksKeyProvider(
            new FixedMonitor<EdgeSecurityOptions>(opts),
            logger: NullLogger<JwksKeyProvider>.Instance);
        jwksProvider.UpdateKeys([esPub]);

        var revocationCache = new InMemoryTokenRevocationCache(Options.Create(opts));
        var permissionEvaluator = new FailClosedEdgePermissionEvaluator();
        var subscriber = new EdgeAuthInvalidationSubscriber(revocationCache, permissionEvaluator);

        bool nextCalled = false;
        var middleware = new TokenValidationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            revocationCache,
            Options.Create(opts));

        ContextService CreateContextService(HttpContext httpCtx) => new(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = httpCtx },
            jwksProvider,
            Options.Create(opts));

        string validJwt = MintV3Jwt(esPriv, SecurityAlgorithms.EcdsaSha256, sub: "acc-1", sid: "sid-1", jti: "jti-1", permVer: 1);

        // 1. Missing bearer token -> 401
        var noHeaderCtx = new DefaultHttpContext();
        noHeaderCtx.Request.Path = "/api/Account/Profile";
        await middleware.InvokeAsync(noHeaderCtx, CreateContextService(noHeaderCtx));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, noHeaderCtx.Response.StatusCode);

        // 2. Unhydrated L1 revocation store -> 503 Service Unavailable (Fail-Closed!)
        var unhydratedCtx = new DefaultHttpContext();
        unhydratedCtx.Request.Path = "/api/Account/Profile";
        unhydratedCtx.Request.Headers.Authorization = $"Bearer {validJwt}";
        await middleware.InvokeAsync(unhydratedCtx, CreateContextService(unhydratedCtx));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unhydratedCtx.Response.StatusCode);

        // 3. Hydrate L1 store -> valid token succeeds (200)
        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 1,
            GeneratedUtc = DateTime.UtcNow
        });

        var okCtx = new DefaultHttpContext();
        okCtx.Request.Path = "/api/Account/Profile";
        okCtx.Request.Headers.Authorization = $"Bearer {validJwt}";
        await middleware.InvokeAsync(okCtx, CreateContextService(okCtx));
        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);

        // 4. Token missing required V3 claim (perm_ver) -> 401
        nextCalled = false;
        string missingPermVerJwt = MintV3Jwt(esPriv, SecurityAlgorithms.EcdsaSha256, permVer: null);
        var missingClaimCtx = new DefaultHttpContext();
        missingClaimCtx.Request.Path = "/api/Account/Profile";
        missingClaimCtx.Request.Headers.Authorization = $"Bearer {missingPermVerJwt}";
        await middleware.InvokeAsync(missingClaimCtx, CreateContextService(missingClaimCtx));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, missingClaimCtx.Response.StatusCode);

        // 5. Push invalidation revoking sid/jti -> 401
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.SessionRevoked,
            SessionId = "sid-1",
            JwtId = "jti-1",
            ExpiresUtc = DateTime.UtcNow.AddMinutes(10)
        });
        var revokedCtx = new DefaultHttpContext();
        revokedCtx.Request.Path = "/api/Account/Profile";
        revokedCtx.Request.Headers.Authorization = $"Bearer {validJwt}";
        await middleware.InvokeAsync(revokedCtx, CreateContextService(revokedCtx));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, revokedCtx.Response.StatusCode);

        // 6. Push invalidation disabling account -> 401 even for brand-new sid/jti
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.AccountDisabled,
            AccountId = "acc-disabled",
            IsDisabled = true
        });
        string disabledUserJwt = MintV3Jwt(esPriv, SecurityAlgorithms.EcdsaSha256, sub: "acc-disabled", sid: "sid-fresh", jti: "jti-fresh", permVer: 1);
        var disabledCtx = new DefaultHttpContext();
        disabledCtx.Request.Path = "/api/Account/Profile";
        disabledCtx.Request.Headers.Authorization = $"Bearer {disabledUserJwt}";
        await middleware.InvokeAsync(disabledCtx, CreateContextService(disabledCtx));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, disabledCtx.Response.StatusCode);

        // 7. Stale revocation store beyond MaxStaleWindowSeconds (2s) -> 503 Service Unavailable
        await Task.Delay(2100);
        string freshUserJwt = MintV3Jwt(esPriv, SecurityAlgorithms.EcdsaSha256, sub: "acc-healthy", sid: "sid-healthy", jti: "jti-healthy", permVer: 1);
        var staleCtx = new DefaultHttpContext();
        staleCtx.Request.Path = "/api/Account/Profile";
        staleCtx.Request.Headers.Authorization = $"Bearer {freshUserJwt}";
        await middleware.InvokeAsync(staleCtx, CreateContextService(staleCtx));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, staleCtx.Response.StatusCode);
    }

    [Fact]
    public async Task PermissionValidationMiddleware_And_Evaluator_EnforcesBitmaskPermVerOverridesAndCatalogBump()
    {
        var revocationCache = new InMemoryTokenRevocationCache();
        var evaluator = new FailClosedEdgePermissionEvaluator();
        var subscriber = new EdgeAuthInvalidationSubscriber(revocationCache, evaluator);

        string assemblyName = typeof(DummyEdgeController).Assembly.GetName().Name!;
        string controllerCode = $"{assemblyName}.Billing.Approve";

        static DefaultHttpContext CreateAuthenticatedControllerContext(
            string accountId,
            long permMask,
            long permVer,
            long controllerMask,
            long actionMask)
        {
            var ctx = new DefaultHttpContext();
            var cad = new ControllerActionDescriptor
            {
                ControllerTypeInfo = typeof(DummyEdgeController).GetTypeInfo(),
                RouteValues = new Dictionary<string, string?>
                {
                    ["controller"] = "Billing",
                    ["action"] = "Approve"
                }
            };
            ctx.SetEndpoint(new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(
                    new PermissionControllerAttribute("Billing", controllerMask),
                    new PermissionRequiredAttribute("Approve", actionMask),
                    cad),
                "Billing.Approve"));

            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(SecurityClaimConstants.SubClaim, accountId),
                    new Claim(SecurityClaimConstants.SessionIdClaim, "sid-perm-1"),
                    new Claim(SecurityClaimConstants.JwtIdClaim, "jti-perm-1"),
                    new Claim(SecurityClaimConstants.PermissionBitmaskClaim, permMask.ToString()),
                    new Claim(SecurityClaimConstants.PermissionVersionClaim, permVer.ToString())
                ],
                authenticationType: "Bearer"));
            return ctx;
        }

        async Task<int> InvokePermissionMiddlewareAsync(DefaultHttpContext ctx)
        {
            bool nextCalled = false;
            var middleware = new PermissionValidationMiddleware(
                c =>
                {
                    nextCalled = true;
                    c.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                },
                evaluator);

            var contextService = new ContextService(
                NullLogger<ContextService>.Instance,
                new HttpContextAccessor { HttpContext = ctx },
                new JwksKeyProvider(),
                Options.Create(CreateDefaultEdgeOptions()));

            await middleware.InvokeAsync(ctx, contextService);
            return nextCalled ? StatusCodes.Status200OK : ctx.Response.StatusCode;
        }

        // 1. Insufficient bitmask (perm=1, required=2) -> 403
        Assert.Equal(StatusCodes.Status403Forbidden,
            await InvokePermissionMiddlewareAsync(CreateAuthenticatedControllerContext("acc-perm", permMask: 1, permVer: 1, controllerMask: 2, actionMask: 2)));

        // 2. Matching bitmask (perm=2, required=2) -> 200
        Assert.Equal(StatusCodes.Status200OK,
            await InvokePermissionMiddlewareAsync(CreateAuthenticatedControllerContext("acc-perm", permMask: 2, permVer: 1, controllerMask: 2, actionMask: 2)));

        // 3. Explicit deny override denies even with matching bitmask -> 403
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.PermissionUpdated,
            AccountId = "acc-perm",
            PermissionVersion = 2,
            PermissionOverrides = new Dictionary<string, bool> { [controllerCode] = false }
        });
        Assert.Equal(StatusCodes.Status403Forbidden,
            await InvokePermissionMiddlewareAsync(CreateAuthenticatedControllerContext("acc-perm", permMask: 2, permVer: 2, controllerMask: 2, actionMask: 2)));

        // 4. Stale perm_ver (< 3) rejected with 401 + WWW-Authenticate even if override says allow
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.PermissionUpdated,
            AccountId = "acc-perm",
            PermissionVersion = 3,
            PermissionOverrides = new Dictionary<string, bool> { [controllerCode] = true }
        });
        DefaultHttpContext staleAccountCtx = CreateAuthenticatedControllerContext("acc-perm", permMask: 0, permVer: 2, controllerMask: 2, actionMask: 2);
        Assert.Equal(StatusCodes.Status401Unauthorized,
            await InvokePermissionMiddlewareAsync(staleAccountCtx));
        Assert.Contains("permission_version_stale", staleAccountCtx.Response.Headers.WWWAuthenticate.ToString());

        // Fresh perm_ver=3 with explicit allow override passes even with perm=0 -> 200
        Assert.Equal(StatusCodes.Status200OK,
            await InvokePermissionMiddlewareAsync(CreateAuthenticatedControllerContext("acc-perm", permMask: 0, permVer: 3, controllerMask: 2, actionMask: 2)));

        // 5. Catalog bump invalidates all tokens with perm_ver < CatalogVersion with 401 + WWW-Authenticate
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.CatalogBumped,
            CatalogVersion = 5
        });
        Assert.Equal(5, evaluator.CatalogVersion);
        DefaultHttpContext staleCatalogCtx = CreateAuthenticatedControllerContext("acc-other", permMask: 2, permVer: 4, controllerMask: 2, actionMask: 2);
        Assert.Equal(StatusCodes.Status401Unauthorized,
            await InvokePermissionMiddlewareAsync(staleCatalogCtx));
        Assert.Contains("permission_version_stale", staleCatalogCtx.Response.Headers.WWWAuthenticate.ToString());
        Assert.Equal(StatusCodes.Status200OK,
            await InvokePermissionMiddlewareAsync(CreateAuthenticatedControllerContext("acc-other", permMask: 2, permVer: 5, controllerMask: 2, actionMask: 2)));
    }

    [Fact]
    public async Task PermissionValidationMiddleware_ControllerAndActionNonZeroMasks_EnforcesLogicalAndSemantics()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();

        static DefaultHttpContext CreateContext(long permMask, long controllerMask, long actionMask)
        {
            var ctx = new DefaultHttpContext();
            var cad = new ControllerActionDescriptor
            {
                ControllerTypeInfo = typeof(DummyEdgeController).GetTypeInfo(),
                RouteValues = new Dictionary<string, string?>
                {
                    ["controller"] = "Billing",
                    ["action"] = "Approve"
                }
            };
            ctx.SetEndpoint(new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(
                    new PermissionControllerAttribute("Billing", controllerMask),
                    new PermissionRequiredAttribute("Approve", actionMask),
                    cad),
                "Billing.Approve"));

            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(SecurityClaimConstants.SubClaim, "acc-and-mask"),
                    new Claim(SecurityClaimConstants.SessionIdClaim, "sid-and-1"),
                    new Claim(SecurityClaimConstants.JwtIdClaim, "jti-and-1"),
                    new Claim(SecurityClaimConstants.PermissionBitmaskClaim, permMask.ToString()),
                    new Claim(SecurityClaimConstants.PermissionVersionClaim, "1")
                ],
                authenticationType: "Bearer"));
            return ctx;
        }

        async Task<int> InvokeAsync(DefaultHttpContext ctx)
        {
            bool nextCalled = false;
            var middleware = new PermissionValidationMiddleware(
                c =>
                {
                    nextCalled = true;
                    c.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                },
                evaluator);
            var contextService = new ContextService(
                NullLogger<ContextService>.Instance,
                new HttpContextAccessor { HttpContext = ctx },
                new JwksKeyProvider(),
                Options.Create(CreateDefaultEdgeOptions()));

            await middleware.InvokeAsync(ctx, contextService);
            return nextCalled ? StatusCodes.Status200OK : ctx.Response.StatusCode;
        }

        const long controllerBit = 2; // 0b010
        const long actionBit = 4;     // 0b100

        // User holds ONLY controller bit (2) and lacks stricter action bit (4) -> 403 Forbidden
        Assert.Equal(StatusCodes.Status403Forbidden,
            await InvokeAsync(CreateContext(permMask: controllerBit, controllerMask: controllerBit, actionMask: actionBit)));

        // User holds ONLY action bit (4) and lacks controller bit (2) -> 403 Forbidden
        Assert.Equal(StatusCodes.Status403Forbidden,
            await InvokeAsync(CreateContext(permMask: actionBit, controllerMask: controllerBit, actionMask: actionBit)));

        // User holds BOTH controller and action bits (2 | 4 = 6) -> 200 OK
        Assert.Equal(StatusCodes.Status200OK,
            await InvokeAsync(CreateContext(permMask: controllerBit | actionBit, controllerMask: controllerBit, actionMask: actionBit)));
    }

    [Fact]
    public void EdgeSecurityContracts_ProtoBufSerializerRoundTrip_Succeeds()
    {
        DateTime nowUtc = new(2026, 12, 16, 18, 0, 0, DateTimeKind.Utc);

        var invalidation = new EdgeAuthInvalidationEvent
        {
            EventId = Guid.CreateVersion7(),
            EventType = EdgeAuthInvalidationType.PermissionUpdated,
            AccountId = "acc-proto-1",
            SessionId = "sid-proto-1",
            JwtId = "jti-proto-1",
            ExpiresUtc = nowUtc.AddMinutes(30),
            IsDisabled = false,
            PermissionVersion = 9,
            CatalogVersion = 4,
            PermissionOverrides = new Dictionary<string, bool>
            {
                ["NpOn.SSO.Billing.Approve"] = true,
                ["NpOn.SSO.Billing.Refund"] = false
            },
            OccurredUtc = nowUtc
        };

        var invalidationRoundTrip = RoundTrip(invalidation);
        Assert.Equal(invalidation.EventId, invalidationRoundTrip.EventId);
        Assert.Equal(EdgeAuthInvalidationType.PermissionUpdated, invalidationRoundTrip.EventType);
        Assert.Equal("acc-proto-1", invalidationRoundTrip.AccountId);
        Assert.Equal("sid-proto-1", invalidationRoundTrip.SessionId);
        Assert.Equal("jti-proto-1", invalidationRoundTrip.JwtId);
        Assert.Equal(9L, invalidationRoundTrip.PermissionVersion);
        Assert.Equal(4L, invalidationRoundTrip.CatalogVersion);
        Assert.True(invalidationRoundTrip.PermissionOverrides!["NpOn.SSO.Billing.Approve"]);
        Assert.False(invalidationRoundTrip.PermissionOverrides["NpOn.SSO.Billing.Refund"]);

        var revokedItem = new RevokedTokenSnapshotItem
        {
            SessionOrJwtId = "sid-snap-1",
            ExpiresUtc = nowUtc.AddHours(1)
        };
        var revokedRoundTrip = RoundTrip(revokedItem);
        Assert.Equal("sid-snap-1", revokedRoundTrip.SessionOrJwtId);
        Assert.Equal(revokedItem.ExpiresUtc, revokedRoundTrip.ExpiresUtc);

        var snapshot = new EdgeAuthSnapshotModel
        {
            RevokedTokens = [revokedItem],
            DisabledAccountIds = ["acc-disabled-1"],
            CatalogVersion = 7,
            PermissionOverrides =
            [
                new AccountPermissionSnapshotItem
                {
                    AccountId = "acc-proto-1",
                    PermissionVersion = 9,
                    Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["NpOn.SSO.Billing.Approve"] = true
                    }
                }
            ],
            GeneratedUtc = nowUtc
        };

        var snapshotRoundTrip = RoundTrip(snapshot);
        Assert.Equal(7L, snapshotRoundTrip.CatalogVersion);
        Assert.Single(snapshotRoundTrip.RevokedTokens);
        Assert.Equal("sid-snap-1", snapshotRoundTrip.RevokedTokens[0].SessionOrJwtId);
        Assert.Equal(["acc-disabled-1"], snapshotRoundTrip.DisabledAccountIds);
        Assert.Single(snapshotRoundTrip.PermissionOverrides);
        Assert.True(snapshotRoundTrip.PermissionOverrides[0].Overrides["NpOn.SSO.Billing.Approve"]);

        static T RoundTrip<T>(T value)
        {
            using var ms = new MemoryStream();
            Serializer.Serialize(ms, value);
            ms.Position = 0;
            return Serializer.Deserialize<T>(ms);
        }
    }
}
