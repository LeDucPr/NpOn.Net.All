using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Contracts;
using NpOn.Grpc.Extensions;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore;
using NpOn.Security.EdgeSync;
using NpOn.Security.EdgeSync.Services;
using NpOn.Security.Grpc;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using NpOn.Hosting.AspNetCore.Health;

namespace NpOn.Platform.Tests;

[Collection("GcBenchmark")]
public sealed class PlatformRemediationRegressionTests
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
        long perm = 1,
        long permVer = 1)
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
            Expires = now.AddMinutes(15),
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.EcdsaSha256)
        };
        return JwtHandler.CreateToken(descriptor);
    }

    private sealed class FixedMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    // --- 1. SemVer 3.0.0 Interface Compatibility & EdgeSecurityOptions Default ---

    private sealed class MinimalV300RevocationCache : ITokenRevocationCache
    {
        public bool IsHydrated => true;
        public DateTimeOffset? LastSyncedUtc => DateTimeOffset.UtcNow;
        public ValueTask<bool> IsRevokedAsync(string sessionOrJwtId, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask<bool> IsAccountDisabledAsync(string accountId, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask MarkRevokedAsync(string sessionOrJwtId, DateTimeOffset expiresUtc, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask MarkAccountDisabledAsync(string accountId, bool isDisabled, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ApplySnapshotAsync(EdgeAuthSnapshotModel snapshot, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class MinimalV300PermissionEvaluator : IEdgePermissionEvaluator
    {
        public long CatalogVersion => 1;
        public ValueTask<bool> IsAuthorizedAsync(string accountId, long basePermissionMask, long requiredPermissionMask, string controllerCode, long tokenPermissionVersion, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(basePermissionMask != 0 && requiredPermissionMask != 0 && (basePermissionMask & requiredPermissionMask) != 0);
        public ValueTask<bool> IsAuthorizedAsync(string accountId, long basePermissionMask, long controllerPermissionMask, long actionPermissionMask, string controllerCode, long tokenPermissionVersion, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(basePermissionMask != 0 && controllerPermissionMask != 0 && (basePermissionMask & controllerPermissionMask) != 0);
        public ValueTask ApplyPermissionSnapshotAsync(EdgeAuthSnapshotModel snapshot, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask InvalidateAccountAsync(string accountId, long? newPermissionVersion = null, IReadOnlyDictionary<string, bool>? overrides = null, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask BumpCatalogVersionAsync(long catalogVersion, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task SemVer300Compat_MinimalImplementationsAndThreeArgMiddlewareCtor_WorkCleanly()
    {
        ITokenRevocationCache cache = new MinimalV300RevocationCache();
        Assert.False(cache.IsCapacityExceeded);

        IEdgePermissionEvaluator evaluator = new MinimalV300PermissionEvaluator();
        Assert.False(await evaluator.IsPermissionVersionStaleAsync("acc-1", 1));
#pragma warning disable CS0618
        Assert.False(await evaluator.IsAuthorizedAsync("acc-1", "any.code", 1));
#pragma warning restore CS0618

        // EdgeSecurityOptions must NOT hardcode Kubernetes DNS; defaults to string.Empty and validates non-empty URIs
        var defaultOpts = new EdgeSecurityOptions();
        Assert.Equal(string.Empty, defaultOpts.JwksUri);

        var badServices = new ServiceCollection();
        badServices.AddNpOnEdgeSecurity(o => o.JwksUri = "not-a-valid-uri");
        using ServiceProvider badSp = badServices.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => badSp.GetRequiredService<IOptions<EdgeSecurityOptions>>().Value);

        // Explicit 3-arg TokenValidationMiddleware constructor exists for binary 3.0.0 compatibility
        ConstructorInfo? threeArgCtor = typeof(TokenValidationMiddleware).GetConstructor(
            [typeof(RequestDelegate), typeof(ITokenRevocationCache), typeof(IOptions<EdgeSecurityOptions>)]);
        Assert.NotNull(threeArgCtor);

        var middleware = new TokenValidationMiddleware(_ => Task.CompletedTask, cache, Options.Create(defaultOpts));
        Assert.NotNull(middleware);
    }

    // --- 2. InterServiceHttpDelegatingHandler Fail-Closed ---

    [Fact]
    public async Task InterServiceHttpDelegatingHandler_FailsClosed_WhenJwtModeHasNoTokenService()
    {
        var handler = new InterServiceHttpDelegatingHandler(
            authOptionsMonitor: new FixedMonitor<InterServiceAuthOptions>(new InterServiceAuthOptions
            {
                AuthMode = EInterServiceAuthMode.Jwt,
                ServiceName = "SSO"
            }),
            tokenService: null)
        {
            InnerHandler = new HttpClientHandler()
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var req = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:1/internal");

        await Assert.ThrowsAsync<InvalidOperationException>(() => invoker.SendAsync(req, CancellationToken.None));
    }

    // --- 3. Zero-Allocation O(1) FailClosedEdgePermissionEvaluator.InvalidateAccountAsync ---

    [Fact]
    public async Task FailClosedEdgePermissionEvaluator_TenThousandPushInvalidations_ZeroGen2Collections_AndConsistentWatermarkMerge()
    {
        var evaluator = new FailClosedEdgePermissionEvaluator();
        DateTime snapUtc = DateTime.UtcNow.AddSeconds(-10);

        var initialItems = new List<AccountPermissionSnapshotItem>(1_000);
        for (int i = 0; i < 1_000; i++)
        {
            initialItems.Add(new AccountPermissionSnapshotItem
            {
                AccountId = $"acc-{i}",
                PermissionVersion = 1,
                Overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                {
                    ["account.info.manage"] = true
                }
            });
        }

        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 1,
            SnapshotSequence = 1,
            GeneratedUtc = snapUtc,
            PermissionOverrides = initialItems
        });

        // Warm up before measuring Gen2
        await evaluator.InvalidateAccountAsync("acc-0", newPermissionVersion: 2);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        int gen2Before = GC.CollectionCount(2);

        for (int i = 0; i < 10_000; i++)
        {
            string accountId = $"acc-{i % 1_000}";
            long nextVer = (i / 1_000) + 3;
            await evaluator.InvalidateAccountAsync(accountId, newPermissionVersion: nextVer);
        }

        int gen2After = GC.CollectionCount(2);
        Assert.Equal(gen2Before, gen2After);

        // Verify pushed version is reflected immediately and survives older snapshot merge
        Assert.True(await evaluator.IsPermissionVersionStaleAsync("acc-42", tokenPermissionVersion: 11));
        Assert.False(await evaluator.IsPermissionVersionStaleAsync("acc-42", tokenPermissionVersion: 12));
        Assert.True(await evaluator.IsAuthorizedAsync("acc-42", 0L, 1L, "account.info.manage", tokenPermissionVersion: 12));

        // Older snapshot sequence is ignored; newer snapshot merges push overlay cleanly
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel
        {
            CatalogVersion = 1,
            SnapshotSequence = 2,
            GeneratedUtc = snapUtc.AddSeconds(1),
            PermissionOverrides =
            [
                new AccountPermissionSnapshotItem { AccountId = "acc-42", PermissionVersion = 2 }
            ]
        });

        Assert.True(await evaluator.IsPermissionVersionStaleAsync("acc-42", tokenPermissionVersion: 11));
        Assert.False(await evaluator.IsPermissionVersionStaleAsync("acc-42", tokenPermissionVersion: 12));
    }

    // --- 4. EdgeAuthSyncHostedService BackgroundService Lifecycle & Decorator Support ---

    private sealed class DecoratingSnapshotClient(IEdgeAuthSnapshotClient inner, Action onFetch) : IEdgeAuthSnapshotClient
    {
        public bool IsConfigured => inner.IsConfigured;
        public async Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(long? knownCatalogVersion = null, CancellationToken cancellationToken = default)
        {
            onFetch();
            return await inner.FetchSnapshotAsync(knownCatalogVersion, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CountingSnapshotClient(TaskCompletionSource fetchedTcs) : IEdgeAuthSnapshotClient
    {
        public int FetchCount => Volatile.Read(ref _count);
        private int _count;

        public Task<EdgeAuthSnapshotModel?> FetchSnapshotAsync(long? knownCatalogVersion = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            fetchedTcs.TrySetResult();
            return Task.FromResult<EdgeAuthSnapshotModel?>(new EdgeAuthSnapshotModel
            {
                CatalogVersion = 7,
                SnapshotSequence = 1,
                GeneratedUtc = DateTime.UtcNow
            });
        }
    }

    private sealed class ObservableInvalidationTransport(TaskCompletionSource startedTcs) : IEdgeAuthInvalidationTransport
    {
        public bool WasCancelledPrematurely { get; private set; }

        public async Task RunAsync(
            Func<EdgeAuthInvalidationEvent, CancellationToken, ValueTask> onInvalidation,
            Func<CancellationToken, Task> onResyncRequested,
            CancellationToken cancellationToken)
        {
            startedTcs.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                WasCancelledPrematurely = true;
            }
        }
    }

    [Fact]
    public async Task EdgeAuthSyncHostedService_DoesNotLinkToStartupToken_AndSupportsSnapshotClientDecorators()
    {
        var fetchedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int decoratorCalls = 0;
        var innerClient = new CountingSnapshotClient(fetchedTcs);
        IEdgeAuthSnapshotClient decorated = new DecoratingSnapshotClient(innerClient, () => Interlocked.Increment(ref decoratorCalls));
        var transport = new ObservableInvalidationTransport(transportStartedTcs);

        var revocationCache = new InMemoryTokenRevocationCache();
        var evaluator = new FailClosedEdgePermissionEvaluator();
        var subscriber = new EdgeAuthInvalidationSubscriber(revocationCache, evaluator);

        using var hosted = new EdgeAuthSyncHostedService(
            revocationCache,
            evaluator,
            subscriber,
            Options.Create(new EdgeSecurityOptions { MaxStaleWindowSeconds = 60 }),
            NullLogger<EdgeAuthSyncHostedService>.Instance,
            snapshotClient: decorated,
            invalidationTransport: transport);

        using var startupCts = new CancellationTokenSource();
        await hosted.StartAsync(startupCts.Token);

        // Cancel the startup token immediately after StartAsync completes — BackgroundService loops MUST stay alive!
        await startupCts.CancelAsync();

        await Task.WhenAll(
            fetchedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            transportStartedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        await Task.Delay(150);
        Assert.False(transport.WasCancelledPrematurely);
        Assert.True(decoratorCalls >= 1);
        Assert.True(revocationCache.IsHydrated);
        Assert.Equal(7L, evaluator.CatalogVersion);

        await hosted.StopAsync(CancellationToken.None);
        Assert.True(transport.WasCancelledPrematurely); // now cancelled cleanly by StopAsync
    }

    // --- 5. JwksKeyProvider Cold-Start Failure Cooldown & Single GetSigningKeysAsync Per Request ---

    private sealed class CountingFailJwksHandler : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Func<HttpResponseMessage> Factory { get; set; } = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(Factory());
        }
    }

    private sealed class SpyJwksKeyProvider(SecurityKey key) : IJwksKeyProvider
    {
        private int _getCalls;
        public int GetSigningKeysCalls => Volatile.Read(ref _getCalls);
        public bool HasCachedSigningKeys => true;

        public ValueTask<IReadOnlyCollection<SecurityKey>> GetSigningKeysAsync(string? kid = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _getCalls);
            return ValueTask.FromResult<IReadOnlyCollection<SecurityKey>>([key]);
        }

        public IReadOnlyCollection<SecurityKey> GetSigningKeys(string? kid = null)
        {
            Interlocked.Increment(ref _getCalls);
            return [key];
        }

        public void UpdateKeys(IEnumerable<SecurityKey> keys) { }
    }

    private sealed class SpyPermissionEvaluator(FailClosedEdgePermissionEvaluator inner) : IEdgePermissionEvaluator
    {
        private int _staleChecks;
        public int StaleCheckCount => Volatile.Read(ref _staleChecks);
        public long CatalogVersion => inner.CatalogVersion;

        public ValueTask<bool> IsPermissionVersionStaleAsync(string accountId, long tokenPermissionVersion, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _staleChecks);
            return inner.IsPermissionVersionStaleAsync(accountId, tokenPermissionVersion, cancellationToken);
        }

        public ValueTask<bool> IsAuthorizedAsync(string accountId, long basePermissionMask, long requiredPermissionMask, string controllerCode, long tokenPermissionVersion, CancellationToken cancellationToken = default)
            => inner.IsAuthorizedAsync(accountId, basePermissionMask, requiredPermissionMask, controllerCode, tokenPermissionVersion, cancellationToken);

        public ValueTask<bool> IsAuthorizedAsync(string accountId, long basePermissionMask, long controllerPermissionMask, long actionPermissionMask, string controllerCode, long tokenPermissionVersion, CancellationToken cancellationToken = default)
            => inner.IsAuthorizedAsync(accountId, basePermissionMask, controllerPermissionMask, actionPermissionMask, controllerCode, tokenPermissionVersion, cancellationToken);

        public ValueTask ApplyPermissionSnapshotAsync(EdgeAuthSnapshotModel snapshot, CancellationToken cancellationToken = default)
            => inner.ApplyPermissionSnapshotAsync(snapshot, cancellationToken);

        public ValueTask InvalidateAccountAsync(string accountId, long? newPermissionVersion = null, IReadOnlyDictionary<string, bool>? overrides = null, CancellationToken cancellationToken = default)
            => inner.InvalidateAccountAsync(accountId, newPermissionVersion, overrides, cancellationToken);

        public ValueTask BumpCatalogVersionAsync(long catalogVersion, CancellationToken cancellationToken = default)
            => inner.BumpCatalogVersionAsync(catalogVersion, cancellationToken);
    }

    [Fact]
    public async Task JwksKeyProvider_ColdStartFailure_EnforcesCooldown_AndRecoversAfterCooldown()
    {
        (_, JsonWebKey pubJwk) = CreateEs256Key("recover-kid-1");
        string jwksJson = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new { kty = pubJwk.Kty, use = pubJwk.Use, kid = pubJwk.Kid, alg = pubJwk.Alg, crv = pubJwk.Crv, x = pubJwk.X, y = pubJwk.Y }
            }
        });

        var handler = new CountingFailJwksHandler();
        var opts = new EdgeSecurityOptions
        {
            Issuer = TestIssuer,
            Audience = TestAudience,
            JwksUri = "https://account.npon.local/.well-known/jwks.json",
            JwksRefreshCooldownSeconds = 1
        };

        using var provider = new JwksKeyProvider(
            new FixedMonitor<EdgeSecurityOptions>(opts),
            httpClientFactory: null,
            NullLogger<JwksKeyProvider>.Instance,
            customHandler: handler);

        Assert.False(provider.HasCachedSigningKeys);

        // 15 sequential calls while JWKS is down within 1s cooldown MUST issue only 1 HTTP call
        for (int i = 0; i < 15; i++)
        {
            IReadOnlyCollection<SecurityKey> keys = await provider.GetSigningKeysAsync("recover-kid-1");
            Assert.Empty(keys);
        }
        Assert.Equal(1, handler.Calls);

        // After cooldown elapses and endpoint recovers, next call fetches and caches key
        await Task.Delay(1100);
        handler.Factory = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jwksJson, Encoding.UTF8, "application/json")
        };

        IReadOnlyCollection<SecurityKey> recovered = await provider.GetSigningKeysAsync("recover-kid-1");
        Assert.Equal(2, handler.Calls);
        Assert.Single(recovered);
        Assert.True(provider.HasCachedSigningKeys);
    }

    [Fact]
    public async Task Middlewares_EliminateDoubleJwksLookup_AndDeduplicatePermVerStalenessCheck()
    {
        (ECDsaSecurityKey priv, JsonWebKey pub) = CreateEs256Key("single-call-kid");
        var spyJwks = new SpyJwksKeyProvider(pub);
        var opts = new EdgeSecurityOptions { Issuer = TestIssuer, Audience = TestAudience, AnonymousPathPrefixes = [] };
        var revocationCache = new InMemoryTokenRevocationCache(Options.Create(opts));
        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });

        var spyEval = new SpyPermissionEvaluator(new FailClosedEdgePermissionEvaluator());

        bool finalReached = false;
        var permMiddleware = new PermissionValidationMiddleware(
            _ => { finalReached = true; return Task.CompletedTask; },
            spyEval);
        var tokenMiddleware = new TokenValidationMiddleware(
            ctx => permMiddleware.InvokeAsync(ctx, new ContextService(NullLogger<ContextService>.Instance, new HttpContextAccessor { HttpContext = ctx }, spyJwks, Options.Create(opts))),
            revocationCache,
            Options.Create(opts),
            spyEval);

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Path = "/healthz"; // No AllowAnonymous metadata and empty AnonymousPathPrefixes -> MUST NOT bypass via hardcoded path!
        httpCtx.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new PermissionControllerAttribute("account.status.change", 2L)),
            "HealthzNonAnonymous"));
        httpCtx.Request.Headers.Authorization = $"Bearer {MintJwt(priv, perm: 2L, permVer: 1)}";

        await tokenMiddleware.InvokeAsync(
            httpCtx,
            new ContextService(NullLogger<ContextService>.Instance, new HttpContextAccessor { HttpContext = httpCtx }, spyJwks, Options.Create(opts)));

        Assert.True(finalReached);
        Assert.Equal(1, spyJwks.GetSigningKeysCalls);
        Assert.Equal(1, spyEval.StaleCheckCount);
    }

    // --- 6. Host-Agnostic Logical Code, [OperationContract(Name=...)], [AllowAnonymous] Precedence & Missing [PermissionRequired] ---

    [ServiceContract]
    public interface IPrecedenceAndAliasGrpcService
    {
        [OperationContract]
        Task<CommonResponse<string>> PublicAnonOp();

        [OperationContract]
        Task<CommonResponse<string>> ProtectedOverridesClassAnon();

        [OperationContract]
        Task<CommonResponse<string>> InterServiceOverridesClassAnon();

        [OperationContract(Name = "RenamedGrpcAction")]
        Task<CommonResponse<string>> InternalImplementationNameAsync();
    }

    [AllowAnonymous]
    public sealed class PrecedenceAndAliasGrpcService : IPrecedenceAndAliasGrpcService
    {
        public Task<CommonResponse<string>> PublicAnonOp()
        {
            var r = new CommonResponse<string> { Data = "public-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        // Method-level [PermissionController] WITHOUT [PermissionRequired] overrides class-level [AllowAnonymous]
        // and uses explicit host-agnostic logical Code.
        [PermissionController("account.status.change", 2L)]
        public Task<CommonResponse<string>> ProtectedOverridesClassAnon()
        {
            var r = new CommonResponse<string> { Data = "override-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        // Method-level [InterServiceOnly] overrides class-level [AllowAnonymous]
        [InterServiceOnly]
        public Task<CommonResponse<string>> InterServiceOverridesClassAnon()
        {
            var r = new CommonResponse<string> { Data = "s2s-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }

        // Fallback code MUST honor [OperationContract(Name = "RenamedGrpcAction")]
        [PermissionController(4L)]
        public Task<CommonResponse<string>> InternalImplementationNameAsync()
        {
            var r = new CommonResponse<string> { Data = "renamed-ok" };
            r.SetSuccess();
            return Task.FromResult(r);
        }
    }

    [ApiController]
    [AllowAnonymous]
    private sealed class LogicalCodeMvcController : ControllerBase
    {
        [PermissionController("account.status.change", 2L)]
        public void ChangeStatus() { }

        public void PublicEndpoint() { }

        // Bare parameterless [PermissionController] with zero mask and no Code -> excluded from catalog sync
        [PermissionController]
        public void ZeroMaskNoCode() { }
    }

    [Fact]
    public void PermissionCatalogSync_HonorsLogicalCode_OperationContractName_AllowAnonymousPrecedence_AndReconcilesMasks()
    {
        var sync = new PermissionCatalogSyncService();
        PermissionCatalogSyncBatch batch = sync.BuildCatalogBatch(
            "TestHost",
            typeof(PlatformRemediationRegressionTests).Assembly);

        // 1. Explicit host-agnostic logical code emitted verbatim (NO host prefix!)
        Assert.Contains(batch.Entries, e => e.Code == "account.status.change" && e.Permission == 2L && e.RequiredPermission == 0L);

        // 2. [OperationContract(Name = "RenamedGrpcAction")] honored instead of CLR method name
        Assert.Contains(batch.Entries, e => e.Code == "TestHost.PrecedenceAndAliasGrpcService.RenamedGrpcAction" && e.Permission == 4L);
        Assert.DoesNotContain(batch.Entries, e => e.Code.Contains("InternalImplementationNameAsync", StringComparison.Ordinal));

        // 3. Class-level [AllowAnonymous] methods WITHOUT method-level override stay excluded; [InterServiceOnly] excluded
        Assert.DoesNotContain(batch.Entries, e => e.Code.EndsWith(".PublicAnonOp", StringComparison.Ordinal));
        Assert.DoesNotContain(batch.Entries, e => e.Code.EndsWith(".InterServiceOverridesClassAnon", StringComparison.Ordinal));
        Assert.DoesNotContain(batch.Entries, e => e.Code.EndsWith(".PublicEndpoint", StringComparison.Ordinal));

        // 4. Bare zero-mask [PermissionController] without Code or RequiredPermission is excluded
        Assert.DoesNotContain(batch.Entries, e => e.Code.EndsWith(".ZeroMaskNoCode", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GrpcInterceptor_MethodSecurityOverridesClassAllowAnonymous_AndHonorsLogicalCodeAndOperationContractName()
    {
        (ECDsaSecurityKey esPriv, JsonWebKey esPub) = CreateEs256Key("prec-kid-1");
        var tokenService = new InterServiceTokenService("Strong-Precedence-Test-Secret-Key-At-Least-32-Chars!");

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
        });

        await using WebApplication app = builder.Build();
        app.Services.GetRequiredService<IJwksKeyProvider>().UpdateKeys([esPub]);
        ITokenRevocationCache cache = app.Services.GetRequiredService<ITokenRevocationCache>();
        IEdgePermissionEvaluator evaluator = app.Services.GetRequiredService<IEdgePermissionEvaluator>();
        await cache.ApplySnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });
        await evaluator.ApplyPermissionSnapshotAsync(new EdgeAuthSnapshotModel { CatalogVersion = 1, GeneratedUtc = DateTime.UtcNow });

        app.UseRouting();
        app.UseGrpcServerAuth(requireAuth: true, authMode: EInterServiceAuthMode.Jwt, protectAllNonAnonymousEndpoints: true);
        app.MapGrpcService<PrecedenceAndAliasGrpcService>();

        await app.StartAsync();
        try
        {
            string address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();

            AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
            using GrpcChannel channel = GrpcChannel.ForAddress(address);

            IPrecedenceAndAliasGrpcService CreateClient(Metadata? headers = null)
            {
                CallInvoker invoker = headers is null
                    ? channel.CreateCallInvoker()
                    : channel.CreateCallInvoker().Intercept(m =>
                    {
                        foreach (Metadata.Entry entry in headers)
                            m.Add(entry);
                        return m;
                    });
                return invoker.CreateGrpcService<IPrecedenceAndAliasGrpcService>();
            }

            Metadata S2sHeaders(string? bearer = null)
            {
                var m = new Metadata
                {
                    { DefaultHeaderConstant.GrpcInterServiceAuthToken, tokenService.GenerateToken("SSO") },
                    { DefaultHeaderConstant.GrpcInterServiceServiceName, "SSO" }
                };
                if (!string.IsNullOrWhiteSpace(bearer))
                    m.Add("authorization", $"Bearer {bearer}");
                return m;
            }

            // 1. Plain method on [AllowAnonymous] class stays anonymous
            Assert.Equal("public-ok", (await CreateClient().PublicAnonOp()).Data);

            // 2. Method-level [PermissionController] overrides class-level [AllowAnonymous] -> missing user JWT fails with Unauthenticated!
            RpcException unauthEx = await Assert.ThrowsAsync<RpcException>(() =>
                CreateClient(S2sHeaders()).ProtectedOverridesClassAnon());
            Assert.Equal(StatusCode.Unauthenticated, unauthEx.StatusCode);

            // 3. Explicit host-agnostic logical code override grants access even when user bitmask is 0 (and without [PermissionRequired]!)
            await evaluator.InvalidateAccountAsync(
                "acc-override",
                newPermissionVersion: 2,
                overrides: new Dictionary<string, bool> { ["account.status.change"] = true });
            string overrideJwt = MintJwt(esPriv, sub: "acc-override", perm: 0L, permVer: 2);
            Assert.Equal("override-ok", (await CreateClient(S2sHeaders(overrideJwt)).ProtectedOverridesClassAnon()).Data);

            // 4. Method-level [InterServiceOnly] overrides class-level [AllowAnonymous]:
            //    without S2S auth (even if GrpcServerAuthMiddleware passed due to class [AllowAnonymous]), interceptor checks GrpcAuthHttpContextKeys.AuthMethod -> Unauthenticated!
            RpcException missingS2sEx = await Assert.ThrowsAsync<RpcException>(() =>
                CreateClient().InterServiceOverridesClassAnon());
            Assert.Equal(StatusCode.Unauthenticated, missingS2sEx.StatusCode);

            // 5. [OperationContract(Name = "RenamedGrpcAction")] resolves properly and enforces bitmask 4L
            string mask1Jwt = MintJwt(esPriv, sub: "acc-renamed", perm: 1L, permVer: 1);
            RpcException deniedRenamedEx = await Assert.ThrowsAsync<RpcException>(() =>
                CreateClient(S2sHeaders(mask1Jwt)).InternalImplementationNameAsync());
            Assert.Equal(StatusCode.PermissionDenied, deniedRenamedEx.StatusCode);

            string mask4Jwt = MintJwt(esPriv, sub: "acc-renamed", perm: 4L, permVer: 1);
            Assert.Equal("renamed-ok", (await CreateClient(S2sHeaders(mask4Jwt)).InternalImplementationNameAsync()).Data);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // --- 7. ReadinessContracts: Parallel Probes, Bounded Timeout, Sanitized Error, Idempotency & Standard IHealthCheck Bridge ---

    private sealed class CountingReadyCheck : IReadinessCheck
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string Name => "IdempotentCheck";

        public ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult(ReadinessCheckResult.Ready(Name));
        }
    }

    private sealed class DelayedReadyCheck(string name, TimeSpan delay) : IReadinessCheck
    {
        public string Name => name;
        public async ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return ReadinessCheckResult.Ready(Name);
        }
    }

    private sealed class ThrowingReadyCheck(string name, string secretMessage) : IReadinessCheck
    {
        public string Name => name;
        public ValueTask<ReadinessCheckResult> CheckAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(secretMessage);
    }

    [Fact]
    public async Task ReadinessEndpoints_RunInParallel_EnforceTimeout_SanitizeExceptions_AreIdempotent_AndBridgeToIHealthCheck()
    {
        // A. Parallel execution + idempotent TryAddEnumerable + standard IHealthCheck bridge
        var parallelBuilder = WebApplication.CreateBuilder();
        parallelBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        parallelBuilder.Services.AddNpOnReadinessCheck<CountingReadyCheck>();
        parallelBuilder.Services.AddNpOnReadinessCheck<CountingReadyCheck>(); // duplicate registration MUST be idempotent
        parallelBuilder.Services.AddNpOnReadinessCheck(_ => new DelayedReadyCheck("SlowA", TimeSpan.FromMilliseconds(220)));
        parallelBuilder.Services.AddNpOnReadinessCheck(_ => new DelayedReadyCheck("SlowB", TimeSpan.FromMilliseconds(220)));
        parallelBuilder.Services.AddNpOnReadinessCheck(_ => new DelayedReadyCheck("SlowC", TimeSpan.FromMilliseconds(220)));

        await using WebApplication parallelApp = parallelBuilder.Build();
        parallelApp.MapNpOnHealthEndpoints("ParallelSvc");
        await parallelApp.StartAsync();
        try
        {
            string addr = parallelApp.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(addr) };

            var sw = Stopwatch.StartNew();
            using HttpResponseMessage resp = await client.GetAsync("/healthz/ready");
            sw.Stop();

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            // 3 x 220ms sequential would take >= 660ms; parallel should finish well under 600ms
            Assert.True(sw.ElapsedMilliseconds < 600, $"Expected parallel probe execution (<600ms), actual: {sw.ElapsedMilliseconds}ms");

            var countingCheck = parallelApp.Services.GetServices<IReadinessCheck>().OfType<CountingReadyCheck>().Single();
            Assert.Equal(1, countingCheck.Calls);

            // Standard HealthCheckService bridge MUST execute registered IReadinessCheck probes under tag "ready"
            HealthCheckService hcService = parallelApp.Services.GetRequiredService<HealthCheckService>();
            HealthReport report = await hcService.CheckHealthAsync(
                static r => r.Tags.Contains(NpOnReadinessHealthCheck.ReadyTag, StringComparer.OrdinalIgnoreCase));
            Assert.Equal(HealthStatus.Healthy, report.Status);
            Assert.Contains(NpOnReadinessHealthCheck.RegistrationName, report.Entries.Keys);
        }
        finally
        {
            await parallelApp.StopAsync();
        }

        // B. Sanitized exception (zero raw ex.Message leakage) + bounded per-check timeout ("check_timed_out")
        const string secretExMessage = "Npgsql password=SUPER_SECRET_CREDENTIAL_DO_NOT_LEAK";
        var failBuilder = WebApplication.CreateBuilder();
        failBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        failBuilder.Services.AddNpOnReadinessCheck(_ => new ThrowingReadyCheck("DbProbe", secretExMessage));
        failBuilder.Services.AddNpOnReadinessCheck(_ => new DelayedReadyCheck("HangProbe", TimeSpan.FromSeconds(10)));

        await using WebApplication failApp = failBuilder.Build();
        failApp.MapNpOnHealthEndpoints("FailSvc", perCheckTimeout: TimeSpan.FromMilliseconds(200));
        await failApp.StartAsync();
        try
        {
            string addr = failApp.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(addr) };

            using HttpResponseMessage resp = await client.GetAsync("/healthz/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);

            string body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("SUPER_SECRET_CREDENTIAL_DO_NOT_LEAK", body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(NpOnReadinessHealthCheck.CheckFailedReason, body, StringComparison.Ordinal);
            Assert.Contains(NpOnReadinessHealthCheck.CheckTimedOutReason, body, StringComparison.Ordinal);

            // Standard IHealthCheck bridge ALSO reports Unhealthy without leaking secret
            HealthCheckService hcService = failApp.Services.GetRequiredService<HealthCheckService>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            HealthReport report = await hcService.CheckHealthAsync(
                static r => r.Tags.Contains(NpOnReadinessHealthCheck.ReadyTag),
                cts.Token);
            Assert.Equal(HealthStatus.Unhealthy, report.Status);
            Assert.DoesNotContain("SUPER_SECRET_CREDENTIAL", JsonSerializer.Serialize(report.Entries[NpOnReadinessHealthCheck.RegistrationName].Data));
        }
        finally
        {
            await failApp.StopAsync();
        }
    }
}
