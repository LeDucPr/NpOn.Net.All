using System.Collections.Concurrent;
using System.Net.Sockets;
using Npgsql;
using Xunit.Abstractions;

namespace NpOn.Integration.Tests.Infrastructure;

[CollectionDefinition("RabbitMqVerifySerial", DisableParallelization = true)]
public sealed class RabbitMqVerifySerialCollection;

[CollectionDefinition("PostgresSagaVerifySerial", DisableParallelization = true)]
public sealed class PostgresSagaVerifySerialCollection;

[CollectionDefinition("PostgresAndRabbitMqSagaSerial", DisableParallelization = true)]
public sealed class PostgresAndRabbitMqSagaSerialCollection;

[CollectionDefinition("DriverGcBenchmarks", DisableParallelization = true)]
public sealed class DriverGcBenchmarksCollection;

public static class LiveTestEndpoints
{
    private static readonly ConcurrentDictionary<string, bool> ReachabilityCache = new(StringComparer.Ordinal);

    public static bool RequireLiveTests =>
        string.Equals(Environment.GetEnvironmentVariable("NPON_REQUIRE_LIVE_TESTS"), "true", StringComparison.OrdinalIgnoreCase);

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

    public static string ScyllaHost => GetEnv("NPON_SCYLLA_HOST", "127.0.0.1");

    public static int ScyllaPort =>
        int.TryParse(Environment.GetEnvironmentVariable("NPON_SCYLLA_PORT"), out int p) && p > 0 ? p : 19042;

    public static string ScyllaKeyspace =>
        GetEnv("NPON_SCYLLA_KEYSPACE", ScyllaPort == 9042 ? "scarlight" : "saga_verify_ks");

    public static string MongoConnStr =>
        GetEnv("NPON_MONGO_CONN",
            "mongodb://admin:password@127.0.0.1:27017/?authSource=admin");

    public static string MongoDatabase => GetEnv("NPON_MONGO_DB", "np_on_db");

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
            "127.0.0.1:6379,user=default,password=NpOn.Net-V3_Dragonfly");

    private static string GetEnv(string name, string fallback)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    public static string FindV3RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NpOn.Net.V3.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate NpOn.Net.V3.slnx walking up from AppContext.BaseDirectory.");
    }

    public static string FindAccountCatalogDbPath() =>
        Path.Combine(
            FindV3RepoRoot(),
            "src", "Services", "Account", "StorageAdapter", "NpOn.AccountStorageAdapter", "Catalog", "account_queries.db");

    public static string FindTrackerCatalogDbPath() =>
        Path.Combine(
            FindV3RepoRoot(),
            "src", "Services", "Tracker", "StorageAdapter", "NpOn.TrackerStorageAdapter", "Catalog", "tracker_queries.db");

    public static bool IsTcpReachable(string host, int port, int timeoutMs = 450)
    {
        string key = $"{host}:{port}";
        if (ReachabilityCache.TryGetValue(key, out bool cached))
            return cached;

        bool reachable;
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(host, port);
            reachable = task.Wait(timeoutMs) && client.Connected;
        }
        catch
        {
            reachable = false;
        }

        ReachabilityCache.TryAdd(key, reachable);
        return reachable;
    }

    public static bool CheckEndpointOrSkip(string serviceName, string host, int port, ITestOutputHelper? output = null)
    {
        if (RequireLiveTests || IsTcpReachable(host, port))
            return true;

        output?.WriteLine($"[SKIP-LIVE] {serviceName} at {host}:{port} is not reachable (set NPON_REQUIRE_LIVE_TESTS=true to fail instead of skip).");
        return false;
    }

    public static bool CheckPostgresOrSkip(ITestOutputHelper? output = null)
    {
        var csb = new NpgsqlConnectionStringBuilder(PostgresAccountConnStr);
        return CheckEndpointOrSkip("PostgreSQL", csb.Host ?? "127.0.0.1", csb.Port > 0 ? csb.Port : 5432, output);
    }

    public static bool CheckClickHouseOrSkip(ITestOutputHelper? output = null)
    {
        var uri = ParseHostPortFromConnStr(ClickHouseConnStr, 8123);
        return CheckEndpointOrSkip("ClickHouse", uri.Host, uri.Port, output);
    }

    public static bool CheckRedisOrSkip(ITestOutputHelper? output = null)
    {
        string first = RedisConnStr.Split(',')[0].Trim();
        string[] parts = first.Split(':');
        string host = parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0] : "127.0.0.1";
        int port = parts.Length > 1 && int.TryParse(parts[1], out int p) ? p : 6379;
        return CheckEndpointOrSkip("Redis", host, port, output);
    }

    public static bool CheckRabbitMqPrimaryOrSkip(ITestOutputHelper? output = null)
    {
        if (Uri.TryCreate(RabbitMqPrimaryConnStr, UriKind.Absolute, out Uri? uri))
            return CheckEndpointOrSkip("RabbitMQ-Primary", uri.Host, uri.Port > 0 ? uri.Port : 5672, output);
        return CheckEndpointOrSkip("RabbitMQ-Primary", "127.0.0.1", 5672, output);
    }

    public static bool CheckRabbitMqVerifyOrSkip(ITestOutputHelper? output = null)
    {
        if (Uri.TryCreate(RabbitMqVerifyConnStr, UriKind.Absolute, out Uri? uri))
            return CheckEndpointOrSkip("RabbitMQ-Verify", uri.Host, uri.Port > 0 ? uri.Port : 25672, output);
        return CheckEndpointOrSkip("RabbitMQ-Verify", "127.0.0.1", 25672, output);
    }

    public static bool CheckScyllaOrSkip(ITestOutputHelper? output = null) =>
        CheckEndpointOrSkip("ScyllaDB/Cassandra", ScyllaHost, ScyllaPort, output);

    public static bool CheckMySqlOrSkip(ITestOutputHelper? output = null)
    {
        var hp = ParseHostPortFromConnStr(MySqlConnStr, 3306);
        return CheckEndpointOrSkip("MySQL", hp.Host, hp.Port, output);
    }

    public static bool CheckMongoOrSkip(ITestOutputHelper? output = null)
    {
        if (Uri.TryCreate(MongoConnStr, UriKind.Absolute, out Uri? uri))
            return CheckEndpointOrSkip("MongoDB", uri.Host, uri.Port > 0 ? uri.Port : 27017, output);
        return CheckEndpointOrSkip("MongoDB", "127.0.0.1", 27017, output);
    }

    public static bool CheckMssqlOrSkip(ITestOutputHelper? output = null) =>
        CheckEndpointOrSkip("MSSQL", "127.0.0.1", 1433, output);

    private static (string Host, int Port) ParseHostPortFromConnStr(string connStr, int defaultPort)
    {
        string host = "127.0.0.1";
        int port = defaultPort;
        foreach (string part in connStr.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq].Trim().ToLowerInvariant();
            string v = part[(eq + 1)..].Trim();
            if (k is "host" or "server" or "data source") host = v;
            else if (k == "port" && int.TryParse(v, out int p)) port = p;
        }
        return (host, port);
    }

    public static async Task EnsurePostgresV001SchemaAsync(string? connectionString = null)
    {
        string connStr = connectionString ?? PostgresVerifyConnStr;
        var csb = new NpgsqlConnectionStringBuilder(connStr);
        string targetDb = csb.Database ?? "saga_verify";

        if (!string.Equals(targetDb, "postgres", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(targetDb, "account", StringComparison.OrdinalIgnoreCase))
        {
            var adminCsb = new NpgsqlConnectionStringBuilder(connStr) { Database = "postgres" };
            await using var adminConn = new NpgsqlConnection(adminCsb.ConnectionString);
            await adminConn.OpenAsync();
            await using var checkCmd = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name;", adminConn);
            checkCmd.Parameters.AddWithValue("name", targetDb);
            object? exists = await checkCmd.ExecuteScalarAsync();
            if (exists is null || exists is DBNull)
            {
                await using var createDbCmd = new NpgsqlCommand($"CREATE DATABASE \"{targetDb}\";", adminConn);
                await createDbCmd.ExecuteNonQueryAsync();
            }
        }

        string v3Root = FindV3RepoRoot();
        string parent = Directory.GetParent(v3Root)?.FullName ?? v3Root;
        string sagaSqlPath = Path.Combine(
            parent, "NpOn.Core.Infras", "src", "Saga", "NpOn.Saga.Postgres", "Migrations", "V001__saga_core.sql");

        string ddl = await File.ReadAllTextAsync(sagaSqlPath);
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var ddlCmd = new NpgsqlCommand(ddl, conn);
        await ddlCmd.ExecuteNonQueryAsync();
    }
}
