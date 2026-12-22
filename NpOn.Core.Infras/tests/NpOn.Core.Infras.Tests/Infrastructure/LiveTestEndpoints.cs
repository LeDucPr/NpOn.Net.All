using System.Collections.Concurrent;
using System.Net.Sockets;
using Cassandra;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.HandleFlow;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace NpOn.Core.Infras.Tests.Infrastructure;

public sealed class TestOperationResponse : ICommonOperationResponse
{
    public bool Status { get; set; }
    public EErrorCode? ErrorCode { get; set; }
    public List<string>? ErrorMessages { get; set; }
    public string? Message => ErrorMessages is { Count: > 0 } ? string.Join("; ", ErrorMessages) : null;

    public void SetSuccess()
    {
        Status = true;
        ErrorCode = EErrorCode.NoErrorCode;
    }

    public void SetSuccess(string message)
    {
        Status = true;
        ErrorCode = EErrorCode.NoErrorCode;
        ErrorMessages = [message];
    }

    public void SetFail(EErrorCode code)
    {
        Status = false;
        ErrorCode = code;
        ErrorMessages = [code.ToString()];
    }

    public void SetFail(string? message, EErrorCode code = EErrorCode.NoErrorCode)
    {
        Status = false;
        ErrorCode = code;
        if (!string.IsNullOrWhiteSpace(message))
            ErrorMessages = [message];
    }

    public void SetFail(Exception ex, EErrorCode code = EErrorCode.NoErrorCode)
    {
        Status = false;
        ErrorCode = code;
        ErrorMessages = [ex.Message];
    }

    public void SetFail(IEnumerable<string>? messages, EErrorCode code = EErrorCode.NoErrorCode)
    {
        Status = false;
        ErrorCode = code;
        ErrorMessages = messages?.ToList();
    }
}

[CollectionDefinition("RabbitMqVerifySerial", DisableParallelization = true)]
public sealed class RabbitMqVerifySerialCollection;

[CollectionDefinition("PostgresSagaVerifySerial", DisableParallelization = true)]
public sealed class PostgresSagaVerifySerialCollection;

[CollectionDefinition("PostgresAndRabbitMqSagaSerial", DisableParallelization = true)]
public sealed class PostgresAndRabbitMqSagaSerialCollection;

[CollectionDefinition("DriverGcBenchmarks", DisableParallelization = true)]
public sealed class DriverGcBenchmarksCollection;

public enum ETestAccountStatus
{
    Inactive = 0,
    Active = 1,
    Locked = 2
}

[Flags]
public enum ETestPermission
{
    None = 0,
    Read = 1,
    Write = 2,
    Administrator = 1024
}

public sealed record TestAccountRModel : BaseCtrl
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? FullName { get; set; }
    public string? Email { get; set; }
    public string? PhoneNumber { get; set; }
    public ETestAccountStatus Status { get; set; }
    public ETestPermission Permission { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public override Dictionary<string, string>? FieldMap { get; set; }

    public TestAccountRModel()
    {
        CreateDefaultFieldMapper();
    }

    protected override void FieldMapper()
    {
        FieldMap ??= new(StringComparer.OrdinalIgnoreCase);
        FieldMap[nameof(Id)] = "id";
        FieldMap[nameof(UserName)] = "username";
        FieldMap[nameof(Password)] = "password";
        FieldMap[nameof(FullName)] = "full_name";
        FieldMap[nameof(Email)] = "email";
        FieldMap[nameof(PhoneNumber)] = "phone_number";
        FieldMap[nameof(Status)] = "status";
        FieldMap[nameof(Permission)] = "permission";
        FieldMap[nameof(CreatedAt)] = "created_at";
        FieldMap[nameof(UpdatedAt)] = "updated_at";
    }
}

public static class LiveTestEndpoints
{
    private static readonly ConcurrentDictionary<string, bool> EndpointReachabilityCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool RequireLiveTests =>
        string.Equals(Environment.GetEnvironmentVariable("NPON_REQUIRE_LIVE_TESTS"), "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Environment.GetEnvironmentVariable("NPON_REQUIRE_LIVE_TESTS"), "1", StringComparison.OrdinalIgnoreCase);

    public static string PostgresAccountConnStr =>
        GetEnv("NPON_PG_CONN",
            "Host=127.0.0.1;Port=5432;Username=postgres;Password=password;Database=account;Maximum Pool Size=64;Timeout=5;");

    public static string PostgresVerifyConnStr =>
        GetEnv("NPON_PG_VERIFY_CONN",
            "Host=127.0.0.1;Port=5432;Username=postgres;Password=password;Database=saga_verify;Maximum Pool Size=64;Timeout=5;");

    public static string PostgresAdminConnStr =>
        GetEnv("NPON_PG_ADMIN_CONN",
            "Host=127.0.0.1;Port=5432;Username=postgres;Password=password;Database=postgres;Maximum Pool Size=16;Timeout=5;");

    public static string ClickHouseConnStr =>
        GetEnv("NPON_CH_CONN",
            "Host=127.0.0.1;Port=8123;User=default;Password=password;Database=np_on_db;");

    public static string ScyllaHost =>
        GetEnv("NPON_SCYLLA_HOST", "127.0.0.1");

    public static int ScyllaPort =>
        int.TryParse(Environment.GetEnvironmentVariable("NPON_SCYLLA_PORT"), out int p) && p > 0 ? p : 19042;

    public static string ScyllaKeyspace =>
        GetEnv("NPON_SCYLLA_KEYSPACE", ScyllaPort == 9042 ? "scarlight" : "saga_verify_ks");

    public static string MongoConnStr =>
        GetEnv("NPON_MONGO_CONN",
            "mongodb://admin:password@127.0.0.1:27017/?authSource=admin");

    public static string MongoDatabase =>
        GetEnv("NPON_MONGO_DB", "np_on_db");

    public static string MySqlConnStr =>
        GetEnv("NPON_MYSQL_CONN",
            "Server=127.0.0.1;Port=3306;Database=np_on_db;Uid=root;Pwd=root;AllowLoadLocalInfile=true;ConnectionTimeout=5;");

    public static string RabbitMqPrimaryConnStr =>
        GetEnv("NPON_RABBITMQ_CONN",
            "amqp://rabbitmq:password@127.0.0.1:5672/");

    public static string RabbitMqVerifyConnStr =>
        GetEnv("NPON_RABBITMQ_VERIFY_CONN",
            "amqp://rabbitmq:password@127.0.0.1:25672/");

    public static string RabbitMqChaosContainer =>
        GetEnv("NPON_RABBITMQ_CHAOS_CONTAINER", "npon_verify_rabbitmq");

    public static string RedisConnStr =>
        GetEnv("NPON_REDIS_CONN",
            "127.0.0.1:6379,user=default,password=NpOn.Net-V2_Dragonfly");

    public static string MssqlConnStr =>
        GetEnv("NPON_MSSQL_CONN",
            "Server=127.0.0.1,1433;Database=np_on_db;User Id=sa;Password=password;TrustServerCertificate=True;");

    public static string YugaByteConnStr =>
        GetEnv("NPON_YUGABYTE_CONN",
            "Host=127.0.0.1;Port=5433;Username=yugabyte;Password=yugabyte;Database=yugabyte;Timeout=5;");

    public static string ElasticConnStr =>
        GetEnv("NPON_ELASTIC_CONN", "http://127.0.0.1:9200");

    public static string MinIoEndpoint =>
        GetEnv("NPON_MINIO_ENDPOINT", "127.0.0.1:9000");

    public static string Neo4jConnStr =>
        GetEnv("NPON_NEO4J_CONN", "bolt://127.0.0.1:7687");

    public static string KafkaBootstrapServers =>
        GetEnv("NPON_KAFKA_CONN", "127.0.0.1:9092");

    public static string MqttHost => GetEnv("NPON_MQTT_HOST", "127.0.0.1");
    public static int MqttPort =>
        int.TryParse(Environment.GetEnvironmentVariable("NPON_MQTT_PORT"), out int p) && p > 0 ? p : 1883;

    public static string NatsUrl => GetEnv("NPON_NATS_URL", "nats://127.0.0.1:4222");

    private static string GetEnv(string name, string fallback)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    public static bool IsTcpEndpointReachable(string host, int port, int timeoutMs = 150)
    {
        string key = $"{host}:{port}";
        return EndpointReachabilityCache.GetOrAdd(key, _ =>
        {
            try
            {
                using var tcp = new TcpClient();
                var ar = tcp.BeginConnect(host, port, null, null);
                return ar.AsyncWaitHandle.WaitOne(timeoutMs) && tcp.Connected;
            }
            catch
            {
                return false;
            }
        });
    }

    public static bool CheckEndpointOrSkip(string serviceName, string host, int port, ITestOutputHelper? output = null)
    {
        if (IsTcpEndpointReachable(host, port))
            return true;

        string message = $"[SKIP-LIVE] {serviceName} is not reachable at {host}:{port}. Set NPON_REQUIRE_LIVE_TESTS=true to enforce.";
        output?.WriteLine(message);
        if (RequireLiveTests)
            throw new InvalidOperationException(message);

        return false;
    }

    public static bool CheckPostgresOrSkip(ITestOutputHelper? output = null)
    {
        var csb = new NpgsqlConnectionStringBuilder(PostgresVerifyConnStr);
        return CheckEndpointOrSkip("PostgreSQL", csb.Host ?? "127.0.0.1", csb.Port > 0 ? csb.Port : 5432, output);
    }

    public static bool CheckScyllaOrSkip(ITestOutputHelper? output = null)
        => CheckEndpointOrSkip("ScyllaDB/Cassandra", ScyllaHost, ScyllaPort, output);

    public static bool CheckClickHouseOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("ClickHouse", ClickHouseConnStr, "127.0.0.1", 8123, output);

    public static bool CheckMongoOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("MongoDB", MongoConnStr, "127.0.0.1", 27017, output);

    public static bool CheckMySqlOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("MySQL", MySqlConnStr, "127.0.0.1", 3306, output);

    public static bool CheckRabbitMqVerifyOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("RabbitMQ-Verify", RabbitMqVerifyConnStr, "127.0.0.1", 25672, output);

    public static bool CheckRabbitMqPrimaryOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("RabbitMQ-Primary", RabbitMqPrimaryConnStr, "127.0.0.1", 5672, output);

    public static bool CheckRedisOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("Redis", RedisConnStr, "127.0.0.1", 6379, output);

    public static bool CheckMssqlOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("MSSQL", MssqlConnStr, "127.0.0.1", 1433, output);

    public static bool CheckYugaByteOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("YugaByteDB", YugaByteConnStr, "127.0.0.1", 5433, output);

    public static bool CheckElasticOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("ElasticSearch", ElasticConnStr, "127.0.0.1", 9200, output);

    public static bool CheckMinIoOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("MinIO", MinIoEndpoint, "127.0.0.1", 9000, output);

    public static bool CheckNeo4jOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("Neo4j", Neo4jConnStr, "127.0.0.1", 7687, output);

    public static bool CheckKafkaOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("Kafka", KafkaBootstrapServers, "127.0.0.1", 9092, output);

    public static bool CheckMqttOrSkip(ITestOutputHelper? output = null)
        => CheckEndpointOrSkip("MQTT", MqttHost, MqttPort, output);

    public static bool CheckNatsOrSkip(ITestOutputHelper? output = null)
        => CheckUriOrKeyValueEndpoint("NATS", NatsUrl, "127.0.0.1", 4222, output);

    private static bool CheckUriOrKeyValueEndpoint(
        string serviceName,
        string endpointSpec,
        string defaultHost,
        int defaultPort,
        ITestOutputHelper? output)
    {
        (string host, int port) = ParseHostPort(endpointSpec, defaultHost, defaultPort);
        return CheckEndpointOrSkip(serviceName, host, port, output);
    }

    private static (string Host, int Port) ParseHostPort(string spec, string defaultHost, int defaultPort)
    {
        if (Uri.TryCreate(spec, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            return (uri.Host, uri.Port > 0 ? uri.Port : defaultPort);

        string host = defaultHost;
        int port = defaultPort;

        foreach (string part in spec.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                string k = part[..eq].Trim();
                string v = part[(eq + 1)..].Trim();
                if (k.Equals("Host", StringComparison.OrdinalIgnoreCase) || k.Equals("Server", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = v.IndexOf(',');
                    if (comma > 0 && int.TryParse(v[(comma + 1)..], out int sqlPort))
                    {
                        host = v[..comma].Trim();
                        port = sqlPort;
                    }
                    else
                    {
                        host = v;
                    }
                }
                else if (k.Equals("Port", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int parsedPort))
                {
                    port = parsedPort;
                }
            }
            else if (part.Contains(':'))
            {
                int colon = part.LastIndexOf(':');
                if (colon > 0 && int.TryParse(part[(colon + 1)..], out int hpPort))
                {
                    host = part[..colon].Trim();
                    port = hpPort;
                }
            }
        }

        return (host, port);
    }

    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NpOn.Core.Infras.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate NpOn.Core.Infras.slnx walking up from AppContext.BaseDirectory.");
    }

    public static async Task EnsurePostgresV001SchemaAsync(string? connectionString = null)
    {
        string connStr = connectionString ?? PostgresVerifyConnStr;
        var csb = new NpgsqlConnectionStringBuilder(connStr);
        string targetDb = csb.Database ?? "saga_verify";

        if (!string.Equals(targetDb, "postgres", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(targetDb, "account", StringComparison.OrdinalIgnoreCase))
        {
            var adminBuilder = new NpgsqlConnectionStringBuilder(connStr) { Database = "postgres" };
            await using var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString);
            await adminConn.OpenAsync();
            await using var existsCmd = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @db;", adminConn);
            existsCmd.Parameters.AddWithValue("db", targetDb);
            object? exists = await existsCmd.ExecuteScalarAsync();
            if (exists == null)
            {
                string safeDb = targetDb.Replace("\"", "\"\"");
                await using var createDbCmd = new NpgsqlCommand($"CREATE DATABASE \"{safeDb}\";", adminConn);
                await createDbCmd.ExecuteNonQueryAsync();
            }
        }

        string repoRoot = FindRepoRoot();
        string migrationPath = Path.Combine(repoRoot, "src", "Saga", "NpOn.Saga.Postgres", "Migrations", "V001__saga_core.sql");
        string ddl = await File.ReadAllTextAsync(migrationPath);

        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(ddl, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task EnsureScyllaSchemaAndSeedAsync(string? host = null, int? port = null, string? keyspace = null)
    {
        string h = host ?? ScyllaHost;
        int p = port ?? ScyllaPort;
        string ks = keyspace ?? ScyllaKeyspace;

        using var cluster = Cluster.Builder().AddContactPoint(h).WithPort(p).Build();
        using var session = await cluster.ConnectAsync();

        await session.ExecuteAsync(new SimpleStatement(
            $"CREATE KEYSPACE IF NOT EXISTS {ks} WITH replication = {{'class': 'SimpleStrategy', 'replication_factor': 1}};"));

        await session.ExecuteAsync(new SimpleStatement(
            $"""
            CREATE TABLE IF NOT EXISTS {ks}.acc_srv_account (
                id uuid PRIMARY KEY,
                username text,
                password text,
                full_name text,
                email text,
                phone_number text,
                status int,
                created_at timestamp,
                updated_at timestamp
            );
            """));

        await session.ExecuteAsync(new SimpleStatement(
            $"""
            CREATE TABLE IF NOT EXISTS {ks}.test_all_types (
                col_uuid uuid PRIMARY KEY,
                col_ascii ascii,
                col_bigint bigint,
                col_blob blob,
                col_boolean boolean,
                col_date date,
                col_decimal decimal,
                col_double double,
                col_float float,
                col_inet inet,
                col_int int,
                col_smallint smallint,
                col_tinyint tinyint,
                col_time time,
                col_timestamp timestamp,
                col_timeuuid timeuuid,
                col_text text,
                col_varchar varchar,
                col_varint varint,
                col_list list<text>,
                col_set set<int>,
                col_map map<text, int>
            );
            """));

        var existing = await session.ExecuteAsync(new SimpleStatement($"SELECT id FROM {ks}.acc_srv_account LIMIT 1;"));
        if (!existing.Any())
        {
            var seedId = Guid.Parse("01960000-0000-7000-8000-000000000001");
            await session.ExecuteAsync(new SimpleStatement(
                $"INSERT INTO {ks}.acc_srv_account (id, username, password, full_name, email, phone_number, status, created_at, updated_at) " +
                $"VALUES (?, ?, ?, ?, ?, ?, ?, toTimestamp(now()), toTimestamp(now()));",
                seedId, "seed_scylla_user", "seed_hash", "Seed Scylla User", "seed@npon.vn", "0901234567", 1));
        }
    }
}
