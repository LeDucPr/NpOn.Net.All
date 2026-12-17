using System.Runtime.Versioning;
using System.Text;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NpOn.Grpc.Extensions;
using NpOn.Hosting.AspNetCore;
using NpOn.Observability.Tracker;
using NpOn.Security.Jwt;

namespace NpOn.Platform.Tests;

[CollectionDefinition("SecurityHardeningEnv", DisableParallelization = true)]
public sealed class SecurityHardeningEnvCollection;

[Collection("SecurityHardeningEnv")]
public class ProductionSecretGuardTests
{
    private const string StrongInterServiceSecret =
        "Prod-InterService-HMAC-Secret-2026-Strong-Random-Material-64-Chars!";

    private const string StrongCertPassword =
        "Prod_Cert_Pfx_Passphrase_2026!#Strong";

    private const string StrongPasswordWithSubstring =
        "password_Prod$2026_StrongKey!";

    private const string SamplePemPrivateKey =
        "-----BEGIN EC PRIVATE KEY-----\nMHcCAQEEIExamplePrivateKeyMaterialForTestOnly\n-----END EC PRIVATE KEY-----";

    [Fact]
    public void ResolveIsDevEnvironment_RespectsAppConfigOverrideOverHostEnvironment()
    {
        var devEnv = new StubHostEnvironment(Environments.Development);
        var prodEnv = new StubHostEnvironment(Environments.Production);

        IConfigurationRoot explicitFalse = BuildConfig(new Dictionary<string, string?>
        {
            ["App:IsDevEnvironment"] = "false"
        });
        Assert.False(ProductionSecretGuard.ResolveIsDevEnvironment(explicitFalse, devEnv));
        Assert.False(ProductionSecretGuard.ResolveIsDevEnvironment(explicitFalse, prodEnv));

        IConfigurationRoot explicitTrue = BuildConfig(new Dictionary<string, string?>
        {
            ["App:IsDevEnvironment"] = "true"
        });
        Assert.True(ProductionSecretGuard.ResolveIsDevEnvironment(explicitTrue, prodEnv));
        Assert.True(ProductionSecretGuard.ResolveIsDevEnvironment(explicitTrue, null));

        IConfigurationRoot omitted = BuildConfig(new Dictionary<string, string?>());
        Assert.True(ProductionSecretGuard.ResolveIsDevEnvironment(omitted, devEnv));
        Assert.False(ProductionSecretGuard.ResolveIsDevEnvironment(omitted, prodEnv));
        Assert.False(ProductionSecretGuard.ResolveIsDevEnvironment(omitted, null));

        string? originalAspNetEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", Environments.Development);
            IConfigurationRoot devEnvWithProdGuard = BuildConfig(new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:Jwt:SecretKey"] = ProductionSecretGuard.SampleInterServiceSecretKey
            });

            var ex = Assert.Throws<InvalidOperationException>(() =>
                ProductionSecretGuard.ValidateOrThrow(devEnvWithProdGuard, devEnv));
            Assert.Contains("InterService:Jwt:SecretKey", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(ProductionSecretGuard.SampleInterServiceSecretKey, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", originalAspNetEnv);
        }
    }

    [Fact]
    public void ShouldRequireJwtIssuerPrivateKey_ExemptsSsoEdge_AndRequiresAccountService()
    {
        IConfigurationRoot ssoCfg = BuildConfig(new Dictionary<string, string?> { ["App:Name"] = "SSO" });
        IConfigurationRoot trackerCfg = BuildConfig(new Dictionary<string, string?> { ["App:Name"] = "TrackerService" });
        IConfigurationRoot accountCfg = BuildConfig(new Dictionary<string, string?> { ["App:Name"] = "AccountService" });

        Assert.False(ProductionSecretGuard.ShouldRequireJwtIssuerPrivateKey(ssoCfg));
        Assert.False(ProductionSecretGuard.ShouldRequireJwtIssuerPrivateKey(trackerCfg));
        Assert.True(ProductionSecretGuard.ShouldRequireJwtIssuerPrivateKey(accountCfg));

        // Edge SSO in Production succeeds without JwtIssuer private key
        IConfigurationRoot prodSsoConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["App:Name"] = "SSO",
            ["App:IsDevEnvironment"] = "false",
            ["InterService:AuthMode"] = "Jwt",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret
        });
        new ServiceCollection().AddNpOnHttpEdge(prodSsoConfig);
        new ServiceCollection().AddNpOnProductionSecretGuard(prodSsoConfig);

        // AccountService in Production without JwtIssuer private key fails fast
        IConfigurationRoot prodAccountMissingKey = BuildConfig(new Dictionary<string, string?>
        {
            ["App:Name"] = "AccountService",
            ["App:IsDevEnvironment"] = "false",
            ["InterService:AuthMode"] = "Jwt",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret
        });
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddNpOnGrpcWorker(prodAccountMissingKey));
        Assert.Contains("JwtIssuer:PrivateKeyPem", ex.Message, StringComparison.Ordinal);

        // AccountService with explicit JwtIssuer:PrivateKeyPem succeeds
        IConfigurationRoot prodAccountWithKey = BuildConfig(new Dictionary<string, string?>
        {
            ["App:Name"] = "AccountService",
            ["App:IsDevEnvironment"] = "false",
            ["InterService:AuthMode"] = "Jwt",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
            ["JwtIssuer:PrivateKeyPem"] = SamplePemPrivateKey
        });
        new ServiceCollection().AddNpOnGrpcWorker(prodAccountWithKey);
    }

    public static IEnumerable<object[]> CoreAuthSecretFailureCases()
    {
        yield return
        [
            "Missing JwtIssuer private key when requireJwtIssuerPrivateKey=true",
            new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret
            },
            true,
            new[] { "JwtIssuer:PrivateKeyPem" },
            Array.Empty<string>()
        ];

        yield return
        [
            "AllowEphemeralDevKey=true rejected in Production when requireJwtIssuerPrivateKey=true",
            new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
                ["JwtIssuer:AllowEphemeralDevKey"] = "true",
                ["JwtIssuer:PrivateKeyPem"] = SamplePemPrivateKey
            },
            true,
            new[] { "JwtIssuer:AllowEphemeralDevKey" },
            new[] { SamplePemPrivateKey }
        ];

        yield return
        [
            "Default InterService:Jwt:SecretKey",
            new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:AuthMode"] = "Jwt",
                ["InterService:Jwt:SecretKey"] = ProductionSecretGuard.SampleInterServiceSecretKey
            },
            false,
            new[] { "InterService:Jwt:SecretKey" },
            new[] { ProductionSecretGuard.SampleInterServiceSecretKey }
        ];

        yield return
        [
            "Missing InterService:Jwt:SecretKey",
            new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:AuthMode"] = "Jwt"
            },
            false,
            new[] { "InterService:Jwt:SecretKey" },
            Array.Empty<string>()
        ];

        const string shortInterServiceKey = "TooShortInterSvc_Key_31Chars_12";
        yield return
        [
            "Short (< 32 chars) InterService:Jwt:SecretKey in Jwt mode",
            new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:AuthMode"] = "Jwt",
                ["InterService:Jwt:SecretKey"] = shortInterServiceKey
            },
            false,
            new[] { "InterService:Jwt:SecretKey" },
            new[] { shortInterServiceKey }
        ];

        yield return
        [
            "Default mTLS Client and Server Certificate Passwords",
            new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:AuthMode"] = "Mtls",
                ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
                ["InterService:Certificate:Client:Password"] = ProductionSecretGuard.SampleCertPassword,
                ["InterService:Certificate:Server:Password"] = ProductionSecretGuard.SampleCertPassword
            },
            false,
            new[]
            {
                "InterService:Certificate:Client:Password",
                "InterService:Certificate:Server:Password"
            },
            new[] { ProductionSecretGuard.SampleCertPassword }
        ];

        yield return
        [
            "Missing mTLS Certificate Passwords when AuthMode=Mtls",
            new Dictionary<string, string?>
            {
                ["App:IsDevEnvironment"] = "false",
                ["InterService:AuthMode"] = "Mtls",
                ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret
            },
            false,
            new[]
            {
                "InterService:Certificate:Client:Password",
                "InterService:Certificate:Server:Password"
            },
            Array.Empty<string>()
        ];
    }

    [Theory]
    [MemberData(nameof(CoreAuthSecretFailureCases))]
    public void ValidateOrThrow_WhenProduction_RejectsWeakOrDefaultAuthAndCertSecrets(
        string scenario,
        Dictionary<string, string?> settings,
        bool requireJwtIssuerPrivateKey,
        string[] expectedKeyNames,
        string[] forbiddenSecretValues)
    {
        _ = scenario;
        IConfigurationRoot config = BuildConfig(settings);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ProductionSecretGuard.ValidateOrThrow(config, requireJwtIssuerPrivateKey: requireJwtIssuerPrivateKey));

        foreach (string key in expectedKeyNames)
        {
            Assert.Contains(key, ex.Message, StringComparison.Ordinal);
        }

        foreach (string secret in forbiddenSecretValues)
        {
            Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
        }
    }

    public static IEnumerable<object[]> DatabaseAndMessagingFailureCases()
    {
        const string strongPg = "Host=pg.prod;Port=5432;Username=npon_app;Password=Strong_Prod_Pg#2026!;Database=account;";
        const string strongCh = "Host=ch.prod;Port=8123;User=npon_ch;Password=Strong_Prod_Ch#2026!;Database=np_on_db;";
        const string strongMssql = "Server=mssql.prod;Database=np_on_db;User Id=npon_ms;Password=Strong_Prod_Ms#2026!;";
        const string strongMySql = "Server=mysql.prod;Port=3306;Database=np_on_db;Uid=npon_my;Pwd=Strong_Prod_My#2026!;";

        yield return
        [
            "Databases:Postgres:ConnectionString",
            new Dictionary<string, string?>
            {
                ["Databases:Postgres:Enabled"] = "true",
                ["Databases:Postgres:ConnectionString"] = "Host=localhost;Port=5432;Username=postgres;Password=password;Database=account;"
            },
            new[] { "Password=password", "Host=localhost;Port=5432" }
        ];

        yield return
        [
            "Databases:Postgres:ReadReplicaConnectionStrings",
            new Dictionary<string, string?>
            {
                ["Databases:Postgres:Enabled"] = "true",
                ["Databases:Postgres:ConnectionString"] = strongPg,
                ["Databases:Postgres:ReadReplicaConnectionStrings"] = "Host=pg-ro.prod;Port=5432;Username=postgres;Password=password;Database=account;"
            },
            new[] { "Password=password", "Host=pg-ro.prod" }
        ];

        yield return
        [
            "Databases:ClickHouse:ConnectionString",
            new Dictionary<string, string?>
            {
                ["Databases:ClickHouse:Enabled"] = "true",
                ["Databases:ClickHouse:ConnectionString"] = "Host=192.168.1.11;Port=8123;User=default;Password=password;Database=np_on_db;"
            },
            new[] { "Password=password", "Host=192.168.1.11" }
        ];

        yield return
        [
            "Databases:ClickHouse:ReadReplicaConnectionStrings",
            new Dictionary<string, string?>
            {
                ["Databases:ClickHouse:Enabled"] = "true",
                ["Databases:ClickHouse:ConnectionString"] = strongCh,
                ["Databases:ClickHouse:ReadReplicaConnectionStrings"] = "Host=ch-ro.prod;Port=8123;User=default;Password=password;Database=np_on_db;"
            },
            new[] { "Password=password", "Host=ch-ro.prod" }
        ];

        yield return
        [
            "Databases:Mssql:ConnectionString",
            new Dictionary<string, string?>
            {
                ["Databases:Mssql:Enabled"] = "true",
                ["Databases:Mssql:ConnectionString"] = "Server=localhost;Database=np_on_db;User Id=sa;Password=password;"
            },
            new[] { "Password=password", "Server=localhost" }
        ];

        yield return
        [
            "Databases:Mssql:ReadReplicaConnectionStrings",
            new Dictionary<string, string?>
            {
                ["Databases:Mssql:Enabled"] = "true",
                ["Databases:Mssql:ConnectionString"] = strongMssql,
                ["Databases:Mssql:ReadReplicaConnectionStrings"] = "Server=mssql-ro.prod;Database=np_on_db;Uid=sa;Pwd=123456;"
            },
            new[] { "Pwd=123456", "Server=mssql-ro.prod" }
        ];

        yield return
        [
            "Databases:MySql:ConnectionString",
            new Dictionary<string, string?>
            {
                ["Databases:MySql:Enabled"] = "true",
                ["Databases:MySql:ConnectionString"] = "Server=127.0.0.1;Port=3306;Database=np_on_db;Uid=root;Pwd=root;"
            },
            new[] { "Pwd=root", "Server=127.0.0.1" }
        ];

        yield return
        [
            "Databases:MySql:ReadReplicaConnectionStrings",
            new Dictionary<string, string?>
            {
                ["Databases:MySql:Enabled"] = "true",
                ["Databases:MySql:ConnectionString"] = strongMySql,
                ["Databases:MySql:ReadReplicaConnectionStrings"] = "Server=mysql-ro.prod;Port=3306;Database=np_on_db;Uid=root;Pwd=password;"
            },
            new[] { "Pwd=password", "Server=mysql-ro.prod" }
        ];

        yield return
        [
            "Databases:YugaBytePg:ConnectionStrings",
            new Dictionary<string, string?>
            {
                ["Databases:YugaBytePg:Enabled"] = "true",
                ["Databases:YugaBytePg:ConnectionStrings"] = "Host=127.0.0.1;Port=5433;Username=yugabyte;Password=yugabyte;Database=yugabyte;"
            },
            new[] { "Password=yugabyte", "Port=5433" }
        ];

        yield return
        [
            "Databases:MongoDb:ConnectionString",
            new Dictionary<string, string?>
            {
                ["Databases:MongoDb:Enabled"] = "true",
                ["Databases:MongoDb:ConnectionString"] = "mongodb://admin:password@127.0.0.1:27017/?authSource=admin"
            },
            new[] { "mongodb://admin:password@", "127.0.0.1:27017" }
        ];

        yield return
        [
            "Databases:Redis:ConnectionString",
            new Dictionary<string, string?>
            {
                ["Databases:Redis:Enabled"] = "true",
                ["Databases:Redis:ConnectionString"] = "localhost:6379,user=default,password=NpOn.Net-V2_Dragonfly"
            },
            new[] { "NpOn.Net-V2_Dragonfly", "localhost:6379" }
        ];

        yield return
        [
            "Databases:MinIo:AccessKey",
            new Dictionary<string, string?>
            {
                ["Databases:MinIo:Enabled"] = "true",
                ["Databases:MinIo:AccessKey"] = "minioadmin",
                ["Databases:MinIo:SecretKey"] = "Strong_MinIo_Secret_Key_2026!"
            },
            new[] { "minioadmin" }
        ];

        yield return
        [
            "Messaging:RabbitMq:ConnectionString",
            new Dictionary<string, string?>
            {
                ["Messaging:RabbitMq:Enabled"] = "true",
                ["Messaging:RabbitMq:ConnectionString"] = "amqp://rabbitmq:password@localhost:5672/"
            },
            new[] { "amqp://rabbitmq:password@", "localhost:5672" }
        ];

        yield return
        [
            "Messaging:Kafka:Sasl:Password",
            new Dictionary<string, string?>
            {
                ["Messaging:Kafka:Enabled"] = "true",
                ["Messaging:Kafka:Sasl:Username"] = "npon_admin",
                ["Messaging:Kafka:Sasl:Password"] = ProductionSecretGuard.SampleKafkaSaslPassword
            },
            new[] { ProductionSecretGuard.SampleKafkaSaslPassword }
        ];
    }

    [Theory]
    [MemberData(nameof(DatabaseAndMessagingFailureCases))]
    public void ValidateOrThrow_WhenProduction_RejectsSampleDatabaseAndMessagingSecrets(
        string expectedOffendingKey,
        Dictionary<string, string?> engineSettings,
        string[] forbiddenSubstrings)
    {
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["App:IsDevEnvironment"] = "false",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
            ["JwtIssuer:PrivateKeyPem"] = SamplePemPrivateKey
        };

        foreach (var kv in engineSettings)
        {
            merged[kv.Key] = kv.Value;
        }

        IConfigurationRoot config = BuildConfig(merged);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            ProductionSecretGuard.ValidateOrThrow(config, requireJwtIssuerPrivateKey: true));

        Assert.Contains(expectedOffendingKey, ex.Message, StringComparison.Ordinal);
        foreach (string forbidden in forbiddenSubstrings)
        {
            Assert.DoesNotContain(forbidden, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ValidateOrThrow_WhenProduction_IgnoresDisabledDatabasesAndMessaging()
    {
        IConfigurationRoot config = BuildConfig(new Dictionary<string, string?>
        {
            ["App:IsDevEnvironment"] = "false",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
            ["JwtIssuer:PrivateKeyPem"] = SamplePemPrivateKey,
            ["Databases:Postgres:Enabled"] = "false",
            ["Databases:Postgres:ConnectionString"] = "Host=localhost;Port=5432;Username=postgres;Password=password;Database=account;",
            ["Databases:Redis:Enabled"] = "false",
            ["Databases:Redis:ConnectionString"] = "localhost:6379,user=default,password=NpOn.Net-V2_Dragonfly",
            ["Messaging:RabbitMq:Enabled"] = "false",
            ["Messaging:RabbitMq:ConnectionString"] = "amqp://rabbitmq:password@localhost:5672/",
            ["Messaging:Kafka:Enabled"] = "false",
            ["Messaging:Kafka:Sasl:Username"] = "npon_admin",
            ["Messaging:Kafka:Sasl:Password"] = ProductionSecretGuard.SampleKafkaSaslPassword
        });

        Assert.Empty(ProductionSecretGuard.Validate(config, requireJwtIssuerPrivateKey: true));
        ProductionSecretGuard.ValidateOrThrow(config, requireJwtIssuerPrivateKey: true);
    }

    [Fact]
    public void ValidateOrThrow_StrongPasswordsContainingPasswordSubstring_MustNotTriggerFalsePositive()
    {
        IConfigurationRoot config = BuildConfig(new Dictionary<string, string?>
        {
            ["App:IsDevEnvironment"] = "false",
            ["JwtIssuer:PrivateKeyPem"] = SamplePemPrivateKey,
            ["InterService:AuthMode"] = "Jwt",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
            ["Databases:Redis:Enabled"] = "true",
            ["Databases:Redis:ConnectionString"] = $"redis.prod:6379,user=default,password={StrongPasswordWithSubstring}",
            ["Databases:Postgres:Enabled"] = "true",
            ["Databases:Postgres:ConnectionString"] = $"Host=pg.prod;Port=5432;Username=npon_app;Password={StrongPasswordWithSubstring};Database=account;",
            ["Messaging:RabbitMq:Enabled"] = "true",
            ["Messaging:RabbitMq:ConnectionString"] = $"amqps://prod_user:{StrongPasswordWithSubstring}@mq.prod:5671/",
            ["Messaging:Kafka:Enabled"] = "true",
            ["Messaging:Kafka:Sasl:Username"] = "prod_kafka_user",
            ["Messaging:Kafka:Sasl:Password"] = StrongPasswordWithSubstring
        });

        IReadOnlyList<string> failures = ProductionSecretGuard.Validate(config, requireJwtIssuerPrivateKey: true);
        Assert.Empty(failures);
        ProductionSecretGuard.ValidateOrThrow(config, requireJwtIssuerPrivateKey: true);
    }

    [Fact]
    public void FluentHostingExtensions_ProductionMode_AcceptsStrongSecretsAndRejectsDefaults()
    {
        IConfigurationRoot strongEdgeConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["App:Name"] = "SSO",
            ["App:IsDevEnvironment"] = "false",
            ["InterService:AuthMode"] = "Jwt",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret
        });

        IConfigurationRoot strongWorkerConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["App:Name"] = "TrackerService",
            ["App:IsDevEnvironment"] = "false",
            ["InterService:AuthMode"] = "Jwt",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
            ["Databases:Redis:Enabled"] = "true",
            ["Databases:Redis:ConnectionString"] = $"redis.prod:6379,user=default,password={StrongPasswordWithSubstring}"
        });

        IConfigurationRoot strongMtlsConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["App:IsDevEnvironment"] = "false",
            ["InterService:AuthMode"] = "Mtls",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret,
            ["InterService:Certificate:Client:Password"] = StrongCertPassword,
            ["InterService:Certificate:Server:Password"] = StrongCertPassword
        });

        new ServiceCollection().AddNpOnProductionSecretGuard(strongEdgeConfig, requireJwtIssuerPrivateKey: false);
        new ServiceCollection().AddNpOnProductionSecretGuard(strongMtlsConfig, requireJwtIssuerPrivateKey: false);
        new ServiceCollection().AddNpOnHttpEdge(strongEdgeConfig);
        new ServiceCollection().AddNpOnGrpcWorker(strongWorkerConfig);

        IConfigurationRoot weakWorkerConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["App:IsDevEnvironment"] = "false",
            ["InterService:Jwt:SecretKey"] = ProductionSecretGuard.SampleInterServiceSecretKey
        });

        var workerEx = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddNpOnGrpcWorker(weakWorkerConfig));
        Assert.Contains("InterService:Jwt:SecretKey", workerEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ProductionSecretGuard.SampleInterServiceSecretKey, workerEx.Message, StringComparison.Ordinal);

        IConfigurationRoot accountWorkerMissingJwtKeyConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["App:IsDevEnvironment"] = "false",
            ["App:Name"] = "AccountService",
            ["InterService:Jwt:SecretKey"] = StrongInterServiceSecret
        });

        var accountWorkerEx = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddNpOnGrpcWorker(accountWorkerMissingJwtKeyConfig));
        Assert.Contains("JwtIssuer:PrivateKeyPem", accountWorkerEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpEdgeProgram_And_GrpcWorkerProgram_BuildHost_EnforcesGuardWithoutBlockingOnKestrel()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "NpOnSecretGuardHostTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string prodStrongDir = Path.Combine(tempRoot, "prod-strong");
            Directory.CreateDirectory(prodStrongDir);
            await File.WriteAllTextAsync(Path.Combine(prodStrongDir, "appsettings.yaml"), $$"""
                App:
                  Name: SSO
                  IsDevEnvironment: false
                Host:
                  Domain: "http://127.0.0.1"
                  Port: 0
                Grpc:
                  StandardMode: false
                InterService:
                  Jwt:
                    SecretKey: "{{StrongInterServiceSecret}}"
                Databases:
                  Redis:
                    Enabled: true
                    ConnectionString: "redis.prod:6379,user=default,password={{StrongPasswordWithSubstring}}"
                """, Encoding.UTF8);

            var prodEdgeProgram = new TestHttpEdgeProgram(["--contentRoot", prodStrongDir]);
            await using (WebApplication edgeApp = prodEdgeProgram.Build())
            {
                Assert.NotNull(edgeApp);
            }

            var prodWorkerProgram = new TestWorkerCommonProgram(["--contentRoot", prodStrongDir]);
            await using (WebApplication workerApp = prodWorkerProgram.Build())
            {
                Assert.NotNull(workerApp);
            }

            string devDefaultDir = Path.Combine(tempRoot, "dev-default");
            Directory.CreateDirectory(devDefaultDir);
            await File.WriteAllTextAsync(Path.Combine(devDefaultDir, "appsettings.yaml"), $$"""
                App:
                  Name: TestDevHost
                  IsDevEnvironment: true
                Host:
                  Domain: "http://127.0.0.1"
                  Port: 0
                Grpc:
                  StandardMode: false
                InterService:
                  Jwt:
                    SecretKey: "{{ProductionSecretGuard.SampleInterServiceSecretKey}}"
                Databases:
                  Postgres:
                    Enabled: true
                    ConnectionString: "Host=localhost;Port=5432;Username=postgres;Password=password;Database=account;"
                """, Encoding.UTF8);

            var devEdgeProgram = new TestHttpEdgeProgram(["--contentRoot", devDefaultDir]);
            await using (WebApplication devApp = devEdgeProgram.Build())
            {
                Assert.NotNull(devApp);
            }

            string prodFailDir = Path.Combine(tempRoot, "prod-fail");
            Directory.CreateDirectory(prodFailDir);
            await File.WriteAllTextAsync(Path.Combine(prodFailDir, "appsettings.yaml"), $$"""
                App:
                  Name: AccountService
                  IsDevEnvironment: false
                Host:
                  Domain: "http://127.0.0.1"
                  Port: 0
                Grpc:
                  StandardMode: false
                InterService:
                  Jwt:
                    SecretKey: "{{ProductionSecretGuard.SampleInterServiceSecretKey}}"
                Databases:
                  Postgres:
                    Enabled: true
                    ConnectionString: "Host=localhost;Port=5432;Username=postgres;Password=password;Database=account;"
                """, Encoding.UTF8);

            var failingProgram = new TestWorkerCommonProgram(["--contentRoot", prodFailDir]);
            var ex = Assert.Throws<InvalidOperationException>(() => failingProgram.Build());
            Assert.Contains("InterService:Jwt:SecretKey", ex.Message, StringComparison.Ordinal);
            Assert.Contains("JwtIssuer:PrivateKeyPem", ex.Message, StringComparison.Ordinal);
            Assert.Contains("Databases:Postgres:ConnectionString", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(ProductionSecretGuard.SampleInterServiceSecretKey, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Password=password", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    [Fact]
    public void V3PlatformTypes_TargetNet10AndUseStandardizedNamespaces()
    {
        Type[] coreAndPlatformTypes =
        [
            typeof(EApplicationConfiguration),
            typeof(CommonProgram),
            typeof(HttpEdgeProgram),
            typeof(GrpcWorkerProgram),
            typeof(HostingFluentExtensions),
            typeof(ProductionSecretGuard),
            typeof(NpOnSecurityJwtServiceCollectionExtensions),
            typeof(AddGrpcServiceCollectionExtensions),
            typeof(NpOnObservabilityServiceCollectionExtensions)
        ];

        foreach (Type type in coreAndPlatformTypes)
        {
            var tfm = type.Assembly
                .GetCustomAttributes(typeof(TargetFrameworkAttribute), inherit: false)
                .OfType<TargetFrameworkAttribute>()
                .FirstOrDefault();
            Assert.NotNull(tfm);
            Assert.Equal(".NETCoreApp,Version=v10.0", tfm!.FrameworkName);
        }

        Assert.Equal("NpOn.Hosting.AspNetCore", typeof(CommonProgram).Namespace);
        Assert.Equal("NpOn.Hosting.AspNetCore", typeof(HttpEdgeProgram).Namespace);
        Assert.Equal("NpOn.Hosting.AspNetCore", typeof(GrpcWorkerProgram).Namespace);
        Assert.Equal("NpOn.Security.Jwt", typeof(NpOnSecurityJwtServiceCollectionExtensions).Namespace);
        Assert.Equal("NpOn.Grpc.Extensions", typeof(AddGrpcServiceCollectionExtensions).Namespace);
        Assert.Equal("NpOn.Observability.Tracker", typeof(NpOnObservabilityServiceCollectionExtensions).Namespace);

        Assert.Equal("auth-strict", CommonProgram.RateLimitPolicyAuthStrict);
        Assert.Equal("api-default", CommonProgram.RateLimitPolicyApiDefault);
    }

    private static IConfigurationRoot BuildConfig(IDictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "NpOn.SecretGuard.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestHttpEdgeProgram(string[] args) : HttpEdgeProgram(args);

    private sealed class TestWorkerCommonProgram(string[] args) : GrpcWorkerProgram(args)
    {
        protected override Task ConfigureServices(IServiceCollection services) => Task.CompletedTask;
        protected override Task ConfigurePipeline(WebApplication app) => Task.CompletedTask;
    }
}
