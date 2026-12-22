using System.Collections.Concurrent;
using Common.Extensions.NpOn.BaseDbFactory.Broadcasts;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using NpOn.Grpc.Contracts;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Middlewares;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using StackExchange.Redis;
using Common.Extensions.NpOn.Saga.Ports;
using Common.Extensions.NpOn.Saga.Runtime;
using NpOn.Data.Redis;
using NpOn.Data.Redis.Results;

namespace NpOn.Integration.Tests;

/// <summary>
/// Integration tests for pure V3 stateless Edge Fail-Closed session/JTI revocation,
/// Push Invalidation (<see cref="EdgeAuthInvalidationEvent"/>), and <see cref="AuthenticationService.LogOut"/>.
/// </summary>
public sealed class SessionRevocationTests
{
    [Fact]
    public async Task TokenValidationMiddleware_FailClosed_401OnRevokedSessionOrJtiOrDisabledAccount_503OnUnhydratedOrStaleStore()
    {
        var issuerOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            AllowEphemeralDevKey = true
        };
        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(issuerOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var jwks = new JsonWebKeySet(issuer.GetJwksJson());
        var edgeOpts = Options.Create(new EdgeSecurityOptions
        {
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            FailClosedOnStoreOutage = true,
            MaxStaleWindowSeconds = 60
        });

        using var jwksProvider = new JwksKeyProvider(
            optionsMonitor: null,
            new EmptyHttpClientFactory(),
            NullLogger<JwksKeyProvider>.Instance);
        jwksProvider.UpdateKeys(jwks.GetSigningKeys());

        var revocationCache = new InMemoryTokenRevocationCache(edgeOpts);

        Guid activeAccId = IndexerMode.CreateGuidV7();
        Guid disabledAccId = IndexerMode.CreateGuidV7();
        IssuedJwtToken activeTok = issuer.IssueToken(new AccountRModel { Id = activeAccId, UserName = "active", Permission = EPermission.User }, EAuthentication.WebApp, ELoginType.Default, 1L);
        IssuedJwtToken revokedSidTok = issuer.IssueToken(new AccountRModel { Id = activeAccId, UserName = "revoked-sid", Permission = EPermission.User }, EAuthentication.WebApp, ELoginType.Default, 1L);
        IssuedJwtToken disabledTok = issuer.IssueToken(new AccountRModel { Id = disabledAccId, UserName = "disabled", Permission = EPermission.User }, EAuthentication.WebApp, ELoginType.Default, 1L);

        bool nextCalled = false;
        var middleware = new TokenValidationMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            revocationCache,
            edgeOpts);

        // 1. Unhydrated store with FailClosedOnStoreOutage = true -> 503 Service Unavailable
        DefaultHttpContext unhydratedCtx = CreateBearerContext(activeTok.AccessToken);
        await middleware.InvokeAsync(unhydratedCtx, CreateContextService(unhydratedCtx, jwksProvider, edgeOpts));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unhydratedCtx.Response.StatusCode);

        // Hydrate via cold-start snapshot & push revocation events
        await revocationCache.ApplySnapshotAsync(new EdgeAuthSnapshotModel
        {
            RevokedTokens =
            [
                new RevokedTokenSnapshotItem
                {
                    SessionOrJwtId = revokedSidTok.SessionId,
                    ExpiresUtc = DateTime.UtcNow.AddMinutes(30)
                }
            ],
            DisabledAccountIds = [disabledAccId.ToString("D")],
            GeneratedUtc = DateTime.UtcNow
        });

        // 2. Active token on hydrated store -> 200 OK
        nextCalled = false;
        DefaultHttpContext okCtx = CreateBearerContext(activeTok.AccessToken);
        await middleware.InvokeAsync(okCtx, CreateContextService(okCtx, jwksProvider, edgeOpts));
        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);

        // 3. Revoked sid -> 401 Unauthorized
        nextCalled = false;
        DefaultHttpContext revSidCtx = CreateBearerContext(revokedSidTok.AccessToken);
        await middleware.InvokeAsync(revSidCtx, CreateContextService(revSidCtx, jwksProvider, edgeOpts));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, revSidCtx.Response.StatusCode);

        // 4. Disabled sub -> 401 Unauthorized
        nextCalled = false;
        DefaultHttpContext disabledCtx = CreateBearerContext(disabledTok.AccessToken);
        await middleware.InvokeAsync(disabledCtx, CreateContextService(disabledCtx, jwksProvider, edgeOpts));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, disabledCtx.Response.StatusCode);

        // 5. Push invalidation immediately revokes activeTok.JwtId
        var subscriber = new EdgeAuthInvalidationSubscriber(
            revocationCache,
            new FailClosedEdgePermissionEvaluator());
        await subscriber.HandleInvalidationAsync(new EdgeAuthInvalidationEvent
        {
            EventType = EdgeAuthInvalidationType.SessionRevoked,
            SessionId = activeTok.SessionId,
            JwtId = activeTok.JwtId,
            ExpiresUtc = DateTime.UtcNow.AddMinutes(30)
        });

        nextCalled = false;
        DefaultHttpContext pushedRevCtx = CreateBearerContext(activeTok.AccessToken);
        await middleware.InvokeAsync(pushedRevCtx, CreateContextService(pushedRevCtx, jwksProvider, edgeOpts));
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, pushedRevCtx.Response.StatusCode);
    }

    [Fact]
    public async Task AuthenticationService_LogOut_ImmediatelyRevokesSession_AndIncludesInSnapshotRpc()
    {
        Guid accountId = IndexerMode.CreateGuidV7();
        string activeSessionId = $"sid-live-{Guid.NewGuid():N}";
        string refreshToken = $"rt-{Guid.NewGuid():N}";

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var postgres = new InMemoryPostgresFactoryWrapper();
        var storage = new InMemoryAuthStorageAdapter();

        storage.SeedAccount(new AccountRModel
        {
            Id = accountId,
            UserName = "revocation_user",
            Password = PasswordSecurityMode.HashPassword("StrongPass@123!"),
            FullName = "Revocation User",
            PhoneNumber = "0900000001",
            Email = "revocation@npon.vn",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        });

        storage.SeedLogin(new AccountLoginRModel
        {
            Id = IndexerMode.CreateGuidV7(),
            AccountId = accountId,
            UserName = "revocation_user",
            Password = "hashed-password",
            AuthType = EAuthentication.WebApp,
            LoginType = ELoginType.Default,
            SessionId = activeSessionId,
            RefreshToken = refreshToken,
            Token = "jwt-placeholder",
            MinuteExpire = 60,
            TokenStatus = ETokenStatus.Active
        });

        var jwtOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            AllowEphemeralDevKey = true
        };
        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(jwtOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var runtimeCtx = new SagaRuntimeContext(
            executor: null,
            auditChannel: null,
            loggerFactory: null,
            fieldPlugins: null,
            coreOptions: new NpOnSagaCoreOptions(),
            telemetryObserver: null,
            postgresMergeStrategy: new StubSagaPostgresMergeStrategy());

        var authService = new AuthenticationService(
            postgres,
            storage,
            new StubPermissionInternalService(),
            redisRepo,
            issuer,
            Options.Create(jwtOpts),
            NullLogger<AuthenticationService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        // 1. LogOut succeeds and marks session revoked synchronously
        var logoutRes = await authService.LogOut(new AccountLogoutQuery
        {
            SessionId = activeSessionId,
            ProcessUId = accountId.ToString("D")
        });
        Assert.True(logoutRes.Status, logoutRes.Message);
        Assert.Equal("Logout successful", logoutRes.Data);

        // 2. GetLogonTokenBySessionId immediately sees Inactive
#pragma warning disable CS0618
        var sessionRes = await authService.GetLogonTokenBySessionId(
            new AccountGetLogonInfoBySessionIdQuery { SessionId = activeSessionId });
#pragma warning restore CS0618
        Assert.True(sessionRes.Status, sessionRes.Message);
        Assert.NotNull(sessionRes.Data);
        Assert.Equal(ETokenStatus.Inactive, sessionRes.Data!.TokenStatus);

        // 3. RefreshToken with revoked session fails immediately
        var refreshRes = await authService.RefreshToken(new AccountRefreshTokenQuery
        {
            RefreshToken = refreshToken,
            SessionId = activeSessionId,
            AuthType = EAuthentication.WebApp,
            LoginType = ELoginType.Default
        });
        Assert.False(refreshRes.Status);

        // 4. Cold-start snapshot RPC surfaces the revoked session
        var snapshotRes = await authService.GetEdgeAuthSnapshotAsync(new EdgeAuthSnapshotRequest { KnownCatalogVersion = 0 });
        Assert.True(snapshotRes.Status, snapshotRes.Message);
        Assert.NotNull(snapshotRes.Data);
        Assert.Contains(snapshotRes.Data!.RevokedTokens, t => t.SessionOrJwtId == activeSessionId);
    }

    [Fact]
    public async Task AuthenticationService_ChangeAccountPassword_RevokesActiveSessions_AndPublishesOutboxEvents()
    {
        Guid accountId = IndexerMode.CreateGuidV7();
        string sessionId1 = $"sid-pw-1-{Guid.NewGuid():N}";
        string sessionId2 = $"sid-pw-2-{Guid.NewGuid():N}";
        string jwtId1 = $"jti-pw-1-{Guid.NewGuid():N}";
        string jwtId2 = $"jti-pw-2-{Guid.NewGuid():N}";

        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        await redisRepo.TrackActiveSessionAsync(accountId.ToString("D"), sessionId1, jwtId1, DateTime.UtcNow.AddMinutes(30));
        await redisRepo.TrackActiveSessionAsync(accountId.ToString("D"), sessionId2, jwtId2, DateTime.UtcNow.AddMinutes(30));

        var postgres = new InMemoryPostgresFactoryWrapper();
        var storage = new InMemoryAuthStorageAdapter();
        storage.SeedAccount(new AccountRModel
        {
            Id = accountId,
            UserName = "pw_change_user",
            Password = PasswordSecurityMode.HashPassword("OldPass@123!"),
            FullName = "PW Change User",
            PhoneNumber = "0900000002",
            Email = "pwchange@npon.vn",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        });

        var jwtOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            AllowEphemeralDevKey = true
        };
        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(jwtOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var capturingStrategy = new CapturingSagaPostgresMergeStrategy();
        var runtimeCtx = new SagaRuntimeContext(
            executor: null,
            auditChannel: null,
            loggerFactory: null,
            fieldPlugins: null,
            coreOptions: new NpOnSagaCoreOptions(),
            telemetryObserver: null,
            postgresMergeStrategy: capturingStrategy);

        var authService = new AuthenticationService(
            postgres,
            storage,
            new StubPermissionInternalService(),
            redisRepo,
            issuer,
            Options.Create(jwtOpts),
            NullLogger<AuthenticationService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));

        CommonResponse<bool> res = await authService.ChangeAccountPassword(new AccountChangePasswordCommand
        {
            AccountId = accountId,
            NewPassword = "NewStrongPass@456!"
        });

        Assert.True(res.Status, res.Message);
        Assert.True(res.Data);

        // Both active sessions and their JTIs must be marked revoked immediately
        Assert.True(await redisRepo.IsSessionRevoked(sessionId1));
        Assert.True(await redisRepo.IsSessionRevoked(sessionId2));
        Assert.True(await redisRepo.IsSessionRevoked(jwtId1));
        Assert.True(await redisRepo.IsSessionRevoked(jwtId2));
        Assert.Empty(await redisRepo.GetActiveSessionsAsync(accountId.ToString("D")));

        // Outbox must contain SessionRevokedEvent entries for both active sessions with Reason = PasswordChanged
        List<SagaOutboxEvent> revokedOutboxEvents = capturingStrategy.CapturedOutboxEvents
            .Where(e => string.Equals(e.EventType, nameof(SessionRevokedEvent), StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, revokedOutboxEvents.Count);
        Assert.Contains(revokedOutboxEvents, e => e.EntityKey == sessionId1 && e.PayloadJson.Contains("PasswordChanged", StringComparison.Ordinal));
        Assert.Contains(revokedOutboxEvents, e => e.EntityKey == sessionId2 && e.PayloadJson.Contains("PasswordChanged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AccountTokenAndPermissionRedisRepository_BuildEdgeAuthSnapshotAsync_HydratesAcrossRestart()
    {
        var sharedRedis = new InMemoryRedisFactoryWrapper();
        var writerRepo = new AccountTokenAndPermissionRedisRepository(sharedRedis);

        string accountId = Guid.CreateVersion7().ToString("D");
        string disabledAccountId = Guid.CreateVersion7().ToString("D");
        string revokedSessionId = $"sid-restart-{Guid.NewGuid():N}";
        string revokedJwtId = $"jti-restart-{Guid.NewGuid():N}";
        DateTime expiresUtc = DateTime.UtcNow.AddMinutes(45);

        long bumpedCatalogVer = await writerRepo.BumpPermissionCatalogVersion();
        long accountPermVer = await writerRepo.BumpAccountPermissionVersionAsync(accountId);
        await writerRepo.MarkSessionRevoked(revokedSessionId, expiresUtc);
        await writerRepo.MarkJwtRevoked(revokedJwtId, expiresUtc);
        await writerRepo.MarkAccountDisabled(disabledAccountId, isDisabled: true);
        await writerRepo.SetAccountPermissionState(accountId, new AccountPermissionExceptionCacheState
        {
            CatalogVersion = bumpedCatalogVer,
            PermissionVersion = accountPermVer,
            BasePermissionMask = 1,
            IsAccountActive = true,
            Exceptions =
            [
                new AccountPermissionExceptionCacheItem
                {
                    ControllerCode = "NpOn.SSO.Billing.Approve",
                    AccessPermission = EPermissionAccessController.Enable
                }
            ]
        });

        // Simulate pod restart / cold replica with a brand-new repository instance backed by the same Redis store
        var coldReplicaRepo = new AccountTokenAndPermissionRedisRepository(sharedRedis);
        EdgeAuthSnapshotRModel snapshot = await coldReplicaRepo.BuildEdgeAuthSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.Equal(bumpedCatalogVer, snapshot.CatalogVersion);
        Assert.Contains(snapshot.RevokedTokens, t => t.SessionOrJwtId == revokedSessionId);
        Assert.Contains(snapshot.RevokedTokens, t => t.SessionOrJwtId == revokedJwtId);
        Assert.Contains(disabledAccountId, snapshot.DisabledAccountIds);

        EdgeAuthPermissionOverrideRModel? overrideEntry = snapshot.PermissionOverrides
            .FirstOrDefault(p => string.Equals(p.AccountId, accountId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(overrideEntry);
        Assert.Equal(accountPermVer, overrideEntry!.PermissionVersion);
        Assert.True(overrideEntry.PermissionVersion > bumpedCatalogVer);
        Assert.True(overrideEntry.Overrides["NpOn.SSO.Billing.Approve"]);

        Assert.True(await coldReplicaRepo.IsSessionRevoked(revokedSessionId));
    }

    // =========================================================================
    // Wave 1 — Auth hardening regression tests
    // =========================================================================

    private static (AuthenticationService Service, InMemoryAuthStorageAdapter Storage, AccountTokenAndPermissionRedisRepository Redis, AsymmetricJwtTokenIssuer Issuer)
        CreateWave1AuthService()
    {
        var redisRepo = new AccountTokenAndPermissionRedisRepository();
        var storage = new InMemoryAuthStorageAdapter();
        var jwtOpts = new JwtIssuerOptions
        {
            Algorithm = "ES256",
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            AllowEphemeralDevKey = true
        };
        var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(jwtOpts),
            new ConfigurationBuilder().Build(),
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);
        var runtimeCtx = new SagaRuntimeContext(
            executor: null,
            auditChannel: null,
            loggerFactory: null,
            fieldPlugins: null,
            coreOptions: new NpOnSagaCoreOptions(),
            telemetryObserver: null,
            postgresMergeStrategy: new StubSagaPostgresMergeStrategy());
        var service = new AuthenticationService(
            new InMemoryPostgresFactoryWrapper(),
            storage,
            new StubPermissionInternalService(),
            redisRepo,
            issuer,
            Options.Create(jwtOpts),
            NullLogger<AuthenticationService>.Instance,
            new SagaRuntimeAccessor(runtimeCtx));
        return (service, storage, redisRepo, issuer);
    }

    private static AccountRModel SeedWave1Account(InMemoryAuthStorageAdapter storage, string password = "StrongPass@123!")
    {
        var account = new AccountRModel
        {
            Id = IndexerMode.CreateGuidV7(),
            UserName = "wave1_user",
            Password = PasswordSecurityMode.HashPassword(password),
            Email = "wave1@npon.vn",
            PhoneNumber = "0900000099",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        };
        storage.SeedAccount(account);
        return account;
    }

    [Fact]
    public async Task Wave1_Signup_And_ChangePassword_RejectEmptyPassword()
    {
        var (service, storage, _, issuer) = CreateWave1AuthService();
        using var _issuer = issuer;
        AccountRModel account = SeedWave1Account(storage);

        var signup = await service.Signup(new AccountSignupCommand
        {
            UserName = "new_user",
            Email = "new@npon.vn",
            PhoneNumber = "0911111111",
            Password = "   "
        });
        Assert.False(signup.Status);

        var change = await service.ChangeAccountPassword(new AccountChangePasswordCommand
        {
            AccountId = account.Id,
            NewPassword = ""
        });
        Assert.False(change.Status);
        Assert.False(change.Data);
    }

    [Fact]
    public async Task Wave1_Login_LocksOutAfterFiveFailures_AndRejectsCorrectPasswordWhileLocked()
    {
        var (service, storage, _, issuer) = CreateWave1AuthService();
        using var _issuer = issuer;
        SeedWave1Account(storage);

        for (int i = 0; i < 5; i++)
        {
            var bad = await service.Login(new AccountLoginQuery { UserName = "wave1_user", Password = "wrong-password" });
            Assert.False(bad.Status);
        }

        var locked = await service.Login(new AccountLoginQuery { UserName = "wave1_user", Password = "StrongPass@123!" });
        Assert.False(locked.Status);
        Assert.Contains("locked", locked.Message ?? string.Join(";", locked.ErrorMessages ?? []), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Wave1_Login_IssuesCsprngRefreshToken_WithRefreshExpiry_AndNoPasswordHash()
    {
        var (service, storage, _, issuer) = CreateWave1AuthService();
        using var _issuer = issuer;
        SeedWave1Account(storage);

        var login = await service.Login(new AccountLoginQuery
        {
            UserName = "wave1_user",
            Password = "StrongPass@123!",
            IsEnableMultiDevice = true
        });
        Assert.True(login.Status, login.Message);
        Assert.NotNull(login.Data);
        Assert.Equal(string.Empty, login.Data!.Password);
        Assert.Equal(64, login.Data.RefreshToken!.Length);
        Assert.NotNull(login.Data.RefreshTokenDate);
        Assert.True(login.Data.RefreshTokenDate > DateTime.UtcNow.AddDays(6));

        var domain = new AccountLogin(login.Data with { Password = "leaked-hash" });
        Assert.Equal(string.Empty, domain.Password);
        Assert.Equal(string.Empty, new AccountLoginHist(domain).Password);
        Assert.Equal(string.Empty, (login.Data with { Password = "leaked-hash" }).ToLoginEvent().Password);
    }

    [Fact]
    public async Task Wave1_RefreshToken_RejectsExpiredToken()
    {
        var (service, storage, _, issuer) = CreateWave1AuthService();
        using var _issuer = issuer;
        AccountRModel account = SeedWave1Account(storage);
        string sessionId = $"sid-exp-{Guid.NewGuid():N}";
        string refreshToken = $"rt-exp-{Guid.NewGuid():N}";
        storage.SeedLogin(new AccountLoginRModel
        {
            Id = IndexerMode.CreateGuidV7(),
            AccountId = account.Id,
            UserName = account.UserName,
            SessionId = sessionId,
            RefreshToken = refreshToken,
            RefreshTokenDate = DateTime.UtcNow.AddMinutes(-1),
            MinuteExpire = 15,
            TokenStatus = ETokenStatus.Active
        });

        var res = await service.RefreshToken(new AccountRefreshTokenQuery
        {
            RefreshToken = refreshToken,
            SessionId = sessionId,
            AuthType = EAuthentication.WebApp,
            LoginType = ELoginType.Default
        });
        Assert.False(res.Status);
    }

    [Fact]
    public async Task Wave1_RefreshToken_ConcurrentReplay_OnlyOneSucceeds_AndReuseRevokesSessions()
    {
        var (service, storage, redis, issuer) = CreateWave1AuthService();
        using var _issuer = issuer;
        AccountRModel account = SeedWave1Account(storage);
        string sessionId = $"sid-race-{Guid.NewGuid():N}";
        string refreshToken = $"rt-race-{Guid.NewGuid():N}";
        storage.SeedLogin(new AccountLoginRModel
        {
            Id = IndexerMode.CreateGuidV7(),
            AccountId = account.Id,
            UserName = account.UserName,
            SessionId = sessionId,
            RefreshToken = refreshToken,
            RefreshTokenDate = DateTime.UtcNow.AddDays(1),
            MinuteExpire = 15,
            TokenStatus = ETokenStatus.Active
        });
        await redis.TrackActiveSessionAsync(account.Id.ToString("D"), sessionId, "jti-race", DateTime.UtcNow.AddMinutes(15));

        var query = new AccountRefreshTokenQuery
        {
            RefreshToken = refreshToken,
            SessionId = sessionId,
            AuthType = EAuthentication.WebApp,
            LoginType = ELoginType.Default
        };
        CommonResponse<AccountLoginRModel>[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => service.RefreshToken(query)));

        Assert.Equal(1, results.Count(r => r.Status));
        Assert.True(await redis.IsSessionRevoked(sessionId));
    }

    private static DefaultHttpContext CreateBearerContext(string token)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/api/v1/protected";
        ctx.Request.Headers[HeaderNames.Authorization] = $"Bearer {token}";
        return ctx;
    }

    private static ContextService CreateContextService(HttpContext ctx, IJwksKeyProvider jwksProvider, IOptions<EdgeSecurityOptions> opts) =>
        new(NullLogger<ContextService>.Instance, new HttpContextAccessor { HttpContext = ctx }, jwksProvider, opts);

    private sealed class InMemoryAuthStorageAdapter : IAuthenticationStorageAdapter
    {
        private readonly Dictionary<string, AccountRModel> _accounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, AccountLoginRModel> _loginsByRefresh = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AccountLoginRModel> _loginsBySession = new(StringComparer.Ordinal);

        public void SeedAccount(AccountRModel account) => _accounts[account.Id.ToString("D")] = account;

        public void SeedLogin(AccountLoginRModel login)
        {
            if (!string.IsNullOrWhiteSpace(login.RefreshToken))
                _loginsByRefresh[login.RefreshToken] = login;
            if (!string.IsNullOrWhiteSpace(login.SessionId))
                _loginsBySession[login.SessionId] = login;
        }

        public Task<List<AccountRModel>?> AccountGetByNumberPhoneOrEmailOrUsername(string phoneNumber, string email, string username) =>
            Task.FromResult<List<AccountRModel>?>(_accounts.Values.ToList());

        public Task<AccountRModel?> AccountGetByUsernameAndPassword(string username, string password) =>
            Task.FromResult(_accounts.Values.FirstOrDefault(a => a.UserName == username && a.Password == password));

        public Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string refreshToken) =>
            Task.FromResult<List<AccountLoginRModel>?>(_loginsByRefresh.TryGetValue(refreshToken, out var l) ? [l] : []);

        public Task<AccountRModel?> AccountGetById(string accountId) =>
            Task.FromResult(_accounts.GetValueOrDefault(accountId));

        public Task<List<AccountRModel>?> AccountGetByIds(string[]? accountIds) =>
            Task.FromResult<List<AccountRModel>?>((accountIds ?? []).Select(id => _accounts.GetValueOrDefault(id)).Where(x => x != null).Cast<AccountRModel>().ToList());

        public Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sessionId) =>
            Task.FromResult(_loginsBySession.GetValueOrDefault(sessionId));

        public Task<List<AccountRModel>?> AccountGetDisabledIds() =>
            Task.FromResult<List<AccountRModel>?>(_accounts.Values.Where(a => a.Status != EAccountStatus.Active).ToList());

        public string GetEmbeddedSchemaSql() => string.Empty;
    }

    private sealed class CapturingSagaPostgresMergeStrategy : ISagaPostgresMergeStrategy
    {
        public List<SagaOutboxEvent> CapturedOutboxEvents { get; } = [];

        public bool CanHandle(IBulkCapableFactoryWrapper repository) => true;

        public Task<SagaCommitResult> CommitAsync(
            SagaTransactionExecutionPlan plan,
            CancellationToken cancellationToken = default)
        {
            if (plan.Repository is InMemoryPostgresFactoryWrapper pg)
            {
                foreach (SagaDomainBatchOp op in plan.DomainOps)
                {
                    if (op.Action == ERepositoryAction.Add) pg.AddedDomains.AddRange(op.Domains);
                    else if (op.Action == ERepositoryAction.Update) pg.UpdatedDomains.AddRange(op.Domains);
                    else if (op.Action == ERepositoryAction.Merge) pg.MergedDomains.AddRange(op.Domains);
                }
            }

            CapturedOutboxEvents.AddRange(plan.ExplicitOutboxEvents);

            return Task.FromResult(new SagaCommitResult
            {
                Succeeded = true,
                OutboxInsertedCount = plan.ExplicitOutboxEvents.Count
            });
        }
    }

    private sealed class InMemoryRedisFactoryWrapper : IRedisFactoryWrapper
    {
        private readonly ConcurrentDictionary<string, string> _store = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _hashes = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _sets = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, double>> _sortedSets = new(StringComparer.Ordinal);
        private readonly Lock _counterLock = new();

        public string? FactoryOptionCode => "in-memory-redis";
        public EDb GetDbType() => EDb.Redis;

        private static NpOnWrapperResult Ok()
        {
            var r = new NpOnWrapperResult();
            r.SetSuccess();
            return r;
        }

        public Task<INpOnWrapperResult?> GetAsBaseResult(string key) =>
            Task.FromResult<INpOnWrapperResult?>(Get(key).Result);

        public Task<INpOnWrapperResult?> SetAsBaseResult(string key, string value, TimeSpan? expiry = null)
        {
            _store[key] = value;
            return Task.FromResult<INpOnWrapperResult?>(Ok());
        }

        public Task<INpOnWrapperResult?> DeleteAsBaseResult(string key)
        {
            _store.TryRemove(key, out _);
            _hashes.TryRemove(key, out _);
            _sets.TryRemove(key, out _);
            _sortedSets.TryRemove(key, out _);
            return Task.FromResult<INpOnWrapperResult?>(Ok());
        }

        public Task<RedisValueWrapper?> Get(string key)
        {
            RedisValue val = _store.TryGetValue(key, out string? found) ? (RedisValue)found : RedisValue.Null;
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer(val)));
        }

        public Task<RedisValueWrapper?> Set(string key, string value, TimeSpan? expiry = null)
        {
            _store[key] = value;
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)value)));
        }

        public Task<RedisValueWrapper?> Delete(string key)
        {
            _store.TryRemove(key, out _);
            _hashes.TryRemove(key, out _);
            _sets.TryRemove(key, out _);
            _sortedSets.TryRemove(key, out _);
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)"1")));
        }

        public Task<INpOnWrapperResult?> GetManyAsBaseResult(params string[] keys) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> SetManyAsBaseResult(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Task.FromResult<INpOnWrapperResult?>(Ok());

        public Task<INpOnWrapperResult?> DeleteManyAsBaseResult(params string[] keys)
        {
            foreach (string key in keys)
            {
                _store.TryRemove(key, out _);
                _hashes.TryRemove(key, out _);
                _sets.TryRemove(key, out _);
                _sortedSets.TryRemove(key, out _);
            }
            return Task.FromResult<INpOnWrapperResult?>(Ok());
        }

        public Task<RedisValueWrapper?> GetMany(params string[] keys) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> SetMany(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> DeleteMany(params string[] keys) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> CustomizeString(string commandText) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> CustomizeCommand(INpOnDbCommand command) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<INpOnWrapperResult?> CustomizeStringAsBaseResult(string commandText) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> CustomizeCommandAsBaseResult(INpOnDbCommand command) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Publish(string channel) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Subscribe(BaseBroadcastMessage message) => Task.FromResult<INpOnWrapperResult?>(Ok());

        public Task<RedisValueWrapper?> SetIfNotExistsAsync(string key, string value, TimeSpan? expiry = null)
        {
            bool set = _store.TryAdd(key, value);
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)set)));
        }

        public Task<RedisValueWrapper?> StringIncrementAsync(string key, long value = 1, TimeSpan? expiry = null)
        {
            long next;
            lock (_counterLock)
            {
                long current = _store.TryGetValue(key, out string? existing) && long.TryParse(existing, out long parsed)
                    ? parsed
                    : 0L;
                next = current + value;
                _store[key] = next.ToString();
            }

            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)next)));
        }

        public Task<RedisValueWrapper?> HashGetAsync(string key, string field)
        {
            RedisValue val = _hashes.TryGetValue(key, out var hash) && hash.TryGetValue(field, out string? found)
                ? (RedisValue)found
                : RedisValue.Null;
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer(val)));
        }

        public Task<RedisValueWrapper?> HashSetEntryAsync(string key, string field, string value, TimeSpan? expiry = null)
        {
            var hash = _hashes.GetOrAdd(key, static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
            hash[field] = value;
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)true)));
        }

        public Task<RedisValueWrapper?> HashSetAsync(string key, HashEntry[] entries, TimeSpan? expiry = null)
        {
            var hash = _hashes.GetOrAdd(key, static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
            foreach (HashEntry entry in entries)
            {
                hash[entry.Name.ToString()] = entry.Value.ToString();
            }
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)true)));
        }

        public Task<RedisHashWrapper?> HashGetAllAsync(string key)
        {
            if (!_hashes.TryGetValue(key, out var hash) || hash.IsEmpty)
            {
                return Task.FromResult<RedisHashWrapper?>(new RedisHashWrapper(Array.Empty<HashEntry>()));
            }

            HashEntry[] entries = hash.Select(kvp => new HashEntry(kvp.Key, kvp.Value)).ToArray();
            return Task.FromResult<RedisHashWrapper?>(new RedisHashWrapper(entries));
        }

        public Task<RedisValueWrapper?> HashDeleteAsync(string key, string field) =>
            HashDeleteAsync(key, [field]);

        public Task<RedisValueWrapper?> HashDeleteAsync(string key, params string[] fields)
        {
            long removed = 0;
            if (_hashes.TryGetValue(key, out var hash))
            {
                foreach (string field in fields)
                {
                    if (hash.TryRemove(field, out _))
                        removed++;
                }
            }
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)removed)));
        }

        public Task<RedisValueWrapper?> SetAddAsync(string key, string member, TimeSpan? expiry = null) =>
            SetAddAsync(key, [member], expiry);

        public Task<RedisValueWrapper?> SetAddAsync(string key, string[] members, TimeSpan? expiry = null)
        {
            var set = _sets.GetOrAdd(key, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
            long added = 0;
            foreach (string member in members)
            {
                if (set.TryAdd(member, 1))
                    added++;
            }
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)added)));
        }

        public Task<RedisValueWrapper?> SetRemoveAsync(string key, string member) =>
            SetRemoveAsync(key, [member]);

        public Task<RedisValueWrapper?> SetRemoveAsync(string key, string[] members)
        {
            long removed = 0;
            if (_sets.TryGetValue(key, out var set))
            {
                foreach (string member in members)
                {
                    if (set.TryRemove(member, out _))
                        removed++;
                }
            }
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)removed)));
        }

        public Task<RedisValueWrapper?> SetMembersAsync(string key)
        {
            RedisValue[] values = _sets.TryGetValue(key, out var set)
                ? set.Keys.Select(static k => (RedisValue)k).ToArray()
                : Array.Empty<RedisValue>();
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer(values)));
        }

        public Task<RedisValueWrapper?> SortedSetAddAsync(string key, string member, double score, TimeSpan? expiry = null)
        {
            var zset = _sortedSets.GetOrAdd(key, static _ => new ConcurrentDictionary<string, double>(StringComparer.Ordinal));
            bool added = !zset.ContainsKey(member);
            zset[member] = score;
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)(added ? 1L : 0L))));
        }

        public Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string member) =>
            SortedSetRemoveAsync(key, [member]);

        public Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string[] members)
        {
            long removed = 0;
            if (_sortedSets.TryGetValue(key, out var zset))
            {
                foreach (string member in members)
                {
                    if (zset.TryRemove(member, out _))
                        removed++;
                }
            }
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)removed)));
        }

        public Task<RedisValueWrapper?> SortedSetRangeByScoreAsync(
            string key,
            double minScore = double.NegativeInfinity,
            double maxScore = double.PositiveInfinity,
            Exclude exclude = Exclude.None,
            Order order = Order.Ascending,
            long skip = 0,
            long take = -1)
        {
            if (!_sortedSets.TryGetValue(key, out var zset))
            {
                return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer(Array.Empty<RedisValue>())));
            }

            IEnumerable<KeyValuePair<string, double>> query = zset.Where(kvp => MatchesScore(kvp.Value, minScore, maxScore, exclude));
            query = order == Order.Descending
                ? query.OrderByDescending(kvp => kvp.Value)
                : query.OrderBy(kvp => kvp.Value);

            if (skip > 0)
                query = query.Skip((int)skip);
            if (take >= 0)
                query = query.Take((int)take);

            RedisValue[] values = query.Select(kvp => (RedisValue)kvp.Key).ToArray();
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer(values)));
        }

        public Task<RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(
            string key,
            double minScore = double.NegativeInfinity,
            double maxScore = double.PositiveInfinity,
            Exclude exclude = Exclude.None)
        {
            long removed = 0;
            if (_sortedSets.TryGetValue(key, out var zset))
            {
                foreach (var kvp in zset.Where(kvp => MatchesScore(kvp.Value, minScore, maxScore, exclude)).ToArray())
                {
                    if (zset.TryRemove(kvp.Key, out _))
                        removed++;
                }
            }
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer((RedisValue)removed)));
        }

        private static bool MatchesScore(double score, double min, double max, Exclude exclude)
        {
            bool minOk = (exclude & Exclude.Start) != 0 ? score > min : score >= min;
            bool maxOk = (exclude & Exclude.Stop) != 0 ? score < max : score <= max;
            return minOk && maxOk;
        }

        public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Task.FromResult(new List<T>());
        public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Task.FromResult(new List<T>());
        public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) =>
            Task.FromResult<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?>(new());
        public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain =>
            new NpOnDbCommand(EDb.Redis, "-- in-memory-redis");
        public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
        public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(Ok());
    }
}
