using System.Security.Cryptography;
using System.Text;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Extensions.NpOn.Saga;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.AccountService.Security;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NpOn.Grpc.Contracts;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.LocalQueryCatalog;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using Xunit.Abstractions;
using Common.Extensions.NpOn.Saga.Runtime;
using NpOn.Data.Postgres;
using AccountDomain = MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains.Account;

namespace NpOn.Integration.Tests;

[Collection("PostgresAndRabbitMqSagaSerial")]
public sealed class AuthenticationFlowTests(ITestOutputHelper output)
{
    private static string ComputeLegacyV2Hash(string password, bool isAddMd5 = true)
    {
        if (string.IsNullOrWhiteSpace(password))
            return string.Empty;

        if (isAddMd5)
        {
            byte[] md5Bytes = MD5.HashData(Encoding.ASCII.GetBytes(password));
            password = Convert.ToHexString(md5Bytes).ToLowerInvariant();
        }

        byte[] salt = Encoding.UTF8.GetBytes(ContextServiceCode.DefaultSaltPassword);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 369, HashAlgorithmName.SHA1, 20);
        return Convert.ToBase64String(hash);
    }

    [Fact]
    public void KhaBanh_LegacyHash_RequiresRehash_WhileV3Pbkdf2Sha256_DoesNot()
    {
        const string rawPassword = "Banhditusapve@1234";
        const string expectedLegacyHash = "jyGimGTAj2niJMgxijU7x7iR1RA=";

        string computed = ComputeLegacyV2Hash(rawPassword);
        Assert.Equal(expectedLegacyHash, computed);
        Assert.True(PasswordSecurityMode.NeedsRehash(expectedLegacyHash));
        Assert.True(PasswordSecurityMode.VerifyPassword(rawPassword, expectedLegacyHash, ContextServiceCode.DefaultSaltPassword));

        string v3Hash = PasswordSecurityMode.HashPassword(rawPassword);
        Assert.StartsWith("v2$600000$", v3Hash, StringComparison.Ordinal);
        Assert.False(PasswordSecurityMode.NeedsRehash(v3Hash));
        Assert.True(PasswordSecurityMode.VerifyPassword(rawPassword, v3Hash));
    }

    [Theory]
    [InlineData("ES256")]
    [InlineData("RS256")]
    public async Task AsymmetricJwtTokenIssuer_Es256AndRs256_IssuesStandardV3ClaimsAndJwks(string algorithm)
    {
        var issuerOpts = new JwtIssuerOptions
        {
            Algorithm = algorithm,
            Issuer = "https://sso.npon.local",
            Audience = "npon-api",
            AllowEphemeralDevKey = true,
            AccessTokenExpiresMinutes = 15,
            RefreshTokenExpiresMinutes = 10_080
        };

        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = "Development" })
            .Build();

        using var issuer = new AsymmetricJwtTokenIssuer(
            Options.Create(issuerOpts),
            cfg,
            new TestHostEnvironment("Development"),
            NullLogger<AsymmetricJwtTokenIssuer>.Instance);

        var account = new AccountRModel
        {
            Id = Guid.CreateVersion7(),
            UserName = "v3_asymmetric_user",
            Permission = EPermission.User | EPermission.Administrator,
            Status = EAccountStatus.Active
        };

        IssuedJwtToken issued = issuer.IssueToken(
            account,
            EAuthentication.WebApp,
            ELoginType.Default,
            permissionVersion: 42L);

        Assert.False(string.IsNullOrWhiteSpace(issued.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(issued.SessionId));
        Assert.False(string.IsNullOrWhiteSpace(issued.JwtId));

        string jwksJson = issuer.GetJwksJson();
        var jwks = new JsonWebKeySet(jwksJson);
        SecurityKey publicKey = Assert.Single(jwks.GetSigningKeys());

        var validationParams = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = "https://sso.npon.local",
            ValidateAudience = true,
            ValidAudience = "npon-api",
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = [publicKey],
            ValidateLifetime = true
        };

        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        var result = await handler.ValidateTokenAsync(issued.AccessToken, validationParams);
        Assert.True(result.IsValid, result.Exception?.Message);

        Assert.Equal(account.Id.ToString("D"), result.Claims[SecurityClaimConstants.SubClaim]?.ToString());
        Assert.Equal(issued.SessionId, result.Claims[SecurityClaimConstants.SessionIdClaim]?.ToString());
        Assert.Equal(issued.JwtId, result.Claims[SecurityClaimConstants.JwtIdClaim]?.ToString());
        Assert.Equal("42", result.Claims[SecurityClaimConstants.PermissionVersionClaim]?.ToString());
        Assert.Equal(((long)(EPermission.User | EPermission.Administrator)).ToString(),
            result.Claims[SecurityClaimConstants.PermissionBitmaskClaim]?.ToString());
    }

    [Fact]
    public async Task AuthenticationService_LoginWithLegacyHash_UpgradesToPbkdf2Sha256_AndCompletesLifecycle()
    {
        const string rawPassword = "Banhditusapve@1234";
        const string legacyHash = "jyGimGTAj2niJMgxijU7x7iR1RA=";

        Guid accountId = IndexerMode.CreateGuidV7();
        var storage = new InMemoryAuthStorageAdapter();
        storage.SeedAccount(new AccountRModel
        {
            Id = accountId,
            UserName = "KhaBanh",
            Password = legacyHash,
            FullName = "Kha Banh Legacy",
            PhoneNumber = "0900000999",
            Email = "khabanh@npon.local",
            Status = EAccountStatus.Active,
            Permission = EPermission.User
        });

        var postgres = new InMemoryPostgresFactoryWrapper();
        var redisRepo = new AccountTokenAndPermissionRedisRepository();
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

        // 1. Login with raw password against legacy V2 hash -> succeeds AND triggers NeedsRehash upgrade!
        CommonResponse<AccountLoginRModel> loginRes = await authService.Login(new AccountLoginQuery
        {
            UserName = "KhaBanh",
            Password = rawPassword,
            AuthType = EAuthentication.WebApp,
            ClientId = "v3-rehash-test"
        });

        Assert.True(loginRes.Status, loginRes.Message);
        Assert.NotNull(loginRes.Data);
        Assert.False(string.IsNullOrWhiteSpace(loginRes.Data!.Token));
        Assert.False(string.IsNullOrWhiteSpace(loginRes.Data.RefreshToken));

        AccountDomain? upgradedDomain = postgres.UpdatedDomains.OfType<AccountDomain>().FirstOrDefault();
        Assert.NotNull(upgradedDomain);
        Assert.StartsWith("v2$600000$", upgradedDomain!.Password, StringComparison.Ordinal);
        Assert.False(PasswordSecurityMode.NeedsRehash(upgradedDomain.Password));
        Assert.True(PasswordSecurityMode.VerifyPassword(rawPassword, upgradedDomain.Password));

        // 2. RefreshToken issues rotated asymmetric token
        storage.SeedLogin(loginRes.Data);
        CommonResponse<AccountLoginRModel> refreshRes = await authService.RefreshToken(new AccountRefreshTokenQuery
        {
            RefreshToken = loginRes.Data.RefreshToken!,
            SessionId = loginRes.Data.SessionId,
            AuthType = EAuthentication.WebApp,
            LoginType = ELoginType.Default
        });
        Assert.True(refreshRes.Status, refreshRes.Message);
        Assert.NotEqual(loginRes.Data.Token, refreshRes.Data!.Token);

        // 3. LogOut revokes session synchronously and emits SessionRevoked outbox
        CommonResponse<string> logoutRes = await authService.LogOut(new AccountLogoutQuery
        {
            SessionId = loginRes.Data.SessionId,
            ProcessUId = accountId.ToString("D")
        });
        Assert.True(logoutRes.Status, logoutRes.Message);
        Assert.True(await redisRepo.IsSessionRevoked(loginRes.Data.SessionId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task Postgres_AccountQuery_ShouldSucceed100TimesWithoutFailure()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output))
            return;

        string connStr = LiveTestEndpoints.PostgresAccountConnStr;
        var factory = new PostgresFactoryWrapper(connStr);
        string sql = "SELECT * FROM acc_srv_account WHERE ((LOWER(username) = LOWER(@username)) OR (phone_number = @username))";

        for (int i = 0; i < 100; i++)
        {
            var prms = new List<INpOnDbCommandParam>
            {
                new NpOnDbCommandParam("username", "KhaBanh")
            };

            var result = await factory.ExecuteAsync(sql, prms);
            Assert.NotNull(result);
            Assert.True(result!.Status);

            var account = result.ToFirstOrDefault<AccountRModel>();
            Assert.NotNull(account);
            Assert.True(string.Equals("KhaBanh", account!.UserName, StringComparison.OrdinalIgnoreCase),
                $"Expected username 'KhaBanh' (case-insensitive), got '{account.UserName}'.");
            Assert.Equal(EAccountStatus.Active, account.Status);
            Assert.NotEqual(Guid.Empty, account.Id);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task Postgres_AccountQuery_Concurrent50Tasks_ShouldAllSucceed()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output))
            return;

        string connStr = LiveTestEndpoints.PostgresAccountConnStr;
        var factory = new PostgresFactoryWrapper(connStr, connectionNumber: 100);
        string sql = "SELECT * FROM acc_srv_account WHERE ((LOWER(username) = LOWER(@username)) OR (phone_number = @username))";

        var tasks = Enumerable.Range(0, 50).Select(async _ =>
        {
            var prms = new List<INpOnDbCommandParam>
            {
                new NpOnDbCommandParam("username", "KhaBanh")
            };

            var result = await factory.ExecuteAsync(sql, prms);
            Assert.NotNull(result);
            Assert.True(result!.Status);

            var account = result.ToFirstOrDefault<AccountRModel>();
            Assert.NotNull(account);
            Assert.True(string.Equals("KhaBanh", account!.UserName, StringComparison.OrdinalIgnoreCase),
                $"Expected username 'KhaBanh' (case-insensitive), got '{account.UserName}'.");
        });

        await Task.WhenAll(tasks);
    }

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
            Task.FromResult<List<AccountRModel>?>(_accounts.Values.Where(a =>
                (!string.IsNullOrWhiteSpace(username) && string.Equals(a.UserName, username, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(phoneNumber) && string.Equals(a.PhoneNumber, phoneNumber, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(email) && string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase))).ToList());

        public Task<AccountRModel?> AccountGetByUsernameAndPassword(string username, string password) =>
            Task.FromResult(_accounts.Values.FirstOrDefault(a =>
                string.Equals(a.UserName, username, StringComparison.OrdinalIgnoreCase) && a.Password == password));

        public Task<List<AccountLoginRModel>?> AccountLoginInfoGetByRefreshToken(string refreshToken) =>
            Task.FromResult<List<AccountLoginRModel>?>(_loginsByRefresh.TryGetValue(refreshToken, out var l) ? [l] : []);

        public Task<AccountRModel?> AccountGetById(string accountId) =>
            Task.FromResult(_accounts.TryGetValue(accountId, out var a) ? a : null);

        public Task<List<AccountRModel>?> AccountGetByIds(string[]? accountIds) =>
            Task.FromResult<List<AccountRModel>?>((accountIds ?? []).Select(id => _accounts.GetValueOrDefault(id)).Where(a => a != null).Cast<AccountRModel>().ToList());

        public Task<AccountLoginRModel?> AccountLoginInfoGetBySessionId(string sessionId) =>
            Task.FromResult(_loginsBySession.GetValueOrDefault(sessionId));

        public Task<List<AccountRModel>?> AccountGetDisabledIds() =>
            Task.FromResult<List<AccountRModel>?>(_accounts.Values.Where(a => a.Status != EAccountStatus.Active).ToList());

        public string GetEmbeddedSchemaSql() => string.Empty;
    }
}
