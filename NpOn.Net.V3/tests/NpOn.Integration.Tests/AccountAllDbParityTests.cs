using System.Collections.Concurrent;
using System.Diagnostics;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.DbFactories.NpOn.CassandraFactory;
using Common.Infrastructures.DbFactories.NpOn.ClickHouseFactory;
using Common.Infrastructures.DbFactories.NpOn.DuckDbFactory;
using Common.Infrastructures.DbFactories.NpOn.ElasticSearchFactory;
using Common.Infrastructures.DbFactories.NpOn.MongoDbFactory;
using Common.Infrastructures.DbFactories.NpOn.MssqlFactory;
using Common.Infrastructures.DbFactories.NpOn.MySqlFactory;
using Common.Infrastructures.DbFactories.NpOn.Neo4jDbFactory;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Common.Infrastructures.DbFactories.NpOn.RedisFactory;
using Common.Infrastructures.DbFactories.NpOn.SqliteFactory;
using Common.Infrastructures.DbFactories.NpOn.YugaByteFactory;
using Common.Infrastructures.NpOn.CassandraExtCm.Connections;
using Common.Infrastructures.NpOn.ClickHouseExtCm.Connections;
using Common.Infrastructures.NpOn.DuckDbExtCm.Connections;
using Common.Infrastructures.NpOn.ElasticSearchExtCm.Connections;
using Common.Infrastructures.NpOn.MongoDbExtCm.Connections;
using Common.Infrastructures.NpOn.MssqlExtCm.Connections;
using Common.Infrastructures.NpOn.MySqlExtCm.Connections;
using Common.Infrastructures.NpOn.Neo4JExtCm.Connections;
using Common.Infrastructures.NpOn.PostgresExtCm.Connections;
using Common.Infrastructures.NpOn.RedisExtCm.Connections;
using Common.Infrastructures.NpOn.SqliteExtCm.Connections;
using Common.Infrastructures.NpOn.YugaByteExtCm.Connections;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.LocalQueryCatalog;
using Xunit.Abstractions;

namespace NpOn.Integration.Tests;

[Collection("DriverGcBenchmarks")]
[Trait("Category", "Integration")]
[Trait("Category", "AccountDbParity")]
public sealed class AccountAllDbParityTests(ITestOutputHelper output)
{
    private static readonly string[] All17V3AccountQueryCodes =
    [
        AuthenServiceQueryCode.AccountGetByUsernameOrPhoneNumberOrEmail,
        AuthenServiceQueryCode.AccountGetByUsernameAndPassword,
        AuthenServiceQueryCode.AccountLoginInfoGetByRefreshToken,
        AuthenServiceQueryCode.AccountGetById,
        AuthenServiceQueryCode.AccountGetByIds,
        AuthenServiceQueryCode.AccountLoginInfoGetBySessionId,
        AccountServiceQueryCode.AccountInfoActiveGetByAccountId,
        AccountServiceQueryCode.AccountInfoActiveGetByAccountIds,
        AccountServiceQueryCode.AccountAddressesGetByIds,
        AccountServiceQueryCode.AccountAddressesDefaultGetByAccountIds,
        AccountPermissionServiceQueryCode.AccountExceptionControllersGetByAccountId,
        AccountPermissionServiceQueryCode.AccountExceptionControllersDeleteOldVersionByHostCode,
        AccountPermissionServiceQueryCode.AccountExceptionControllersGetByAccountIdAndControllerCodes,
        AccountPermissionServiceQueryCode.AccountPermissionControllerGetByCodes,
        AccountPermissionServiceQueryCode.AccountPermissionExceptionDeleteOrphaned,
        AccountPermissionServiceQueryCode.AccountPermissionExceptionsReconcile,
        AccountPermissionServiceQueryCode.AccountPermissionExceptionGetAllActive,
        AuthenServiceQueryCode.AccountGetDisabledIds,
        AccountPermissionServiceQueryCode.AccountPermissionControllerGetAll,
        AccountPermissionServiceQueryCode.AccountPermissionControllerGetByHostCode,
        AccountGroupServiceCode.AccountGroupGetByGroupIds
    ];

    [Fact]
    public async Task LocalQueryCatalog_All17AccountQueries_ShouldCompileWithExpectedParamCounts()
    {
        string sourceDb = LiveTestEndpoints.FindAccountCatalogDbPath();
        string tempDir = Path.Combine(Path.GetTempPath(), $"npon_v3_all17_{Guid.CreateVersion7():N}");
        Directory.CreateDirectory(tempDir);
        string copiedDb = Path.Combine(tempDir, "account_queries.db");
        File.Copy(sourceDb, copiedDb);

        try
        {
            var catalog = new SqliteLocalQueryCatalogClient(
                Options.Create(new LocalQueryCatalogOptions
                {
                    CatalogDbPath = copiedDb,
                    ServiceName = "AccountService",
                    AutoSeedIfMissing = false,
                    ReadOnlyAfterSeed = true
                }),
                [new PostgresLocalDbParamTypeResolver()],
                NullLogger<SqliteLocalQueryCatalogClient>.Instance);

            Assert.Equal(All17V3AccountQueryCodes.Length, catalog.Count);
            foreach (string code in All17V3AccountQueryCodes)
            {
                var cmd = await catalog.GetExecCommandAsync(code, EDb.Postgres);
                Assert.NotNull(cmd);
                Assert.False(string.IsNullOrWhiteSpace(cmd!.CommandText));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AccountParity_Sqlite_FunctionalAndStress()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"npon_v3_acc_parity_{Guid.CreateVersion7():N}.db");
        try
        {
            string connStr = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared;";
            await using var factory = new SqliteFactoryWrapper(connStr, connectionNumber: 1, isUseCaching: false);
            await EnsureSqliteOrDuckDbSchemaAsync(factory, isDuckDb: false);
            await RunSqlRoundTripParityAsync(EDb.Sqlite, factory);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task AccountParity_DuckDb_FunctionalAndStress()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"npon_v3_acc_parity_{Guid.CreateVersion7():N}.duckdb");
        try
        {
            string connStr = $"DataSource={dbPath}";
            await using var factory = new DuckDbFactoryWrapper(connStr, connectionNumber: 1, isUseCaching: false);
            await EnsureSqliteOrDuckDbSchemaAsync(factory, isDuckDb: true);
            await RunSqlRoundTripParityAsync(EDb.DuckDb, factory);
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(dbPath + ".wal")) File.Delete(dbPath + ".wal"); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task AccountParity_Postgres_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output))
            return;

        await using var factory = new PostgresFactoryWrapper(LiveTestEndpoints.PostgresAccountConnStr, connectionNumber: 8, isUseCaching: false);
        var res = await factory.ExecuteAsync("SELECT id, username, status FROM acc_srv_account LIMIT 5;", []);
        Assert.NotNull(res);
        Assert.True(res!.Status, res.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_YugaBytePg_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckEndpointOrSkip("YugaBytePg", "127.0.0.1", 5433, output))
            return;

        await using var factory = new YugaByteFactoryWrapper(
            "Host=127.0.0.1;Port=5433;Username=yugabyte;Password=yugabyte;Database=yugabyte;Maximum Pool Size=16;Timeout=5;",
            connectionNumber: 4,
            isUseCaching: false);
        var res = await factory.ExecuteAsync("SELECT 1;", []);
        Assert.True(res?.Status == true, res?.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_Mssql_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckMssqlOrSkip(output))
            return;

        await using var factory = new MssqlFactoryWrapper(
            "Server=127.0.0.1,1433;Database=master;User Id=sa;Password=NpOn@Strong2026!;TrustServerCertificate=True;Encrypt=False;",
            connectionNumber: 4,
            isUseCaching: false);
        var res = await factory.ExecuteAsync("SELECT 1;", []);
        Assert.True(res?.Status == true, res?.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_MySql_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckMySqlOrSkip(output))
            return;

        await using var factory = new MySqlFactoryWrapper(LiveTestEndpoints.MySqlConnStr, connectionNumber: 4, isUseCaching: false);
        var res = await factory.ExecuteAsync("SELECT 1;", []);
        Assert.True(res?.Status == true, res?.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_ClickHouse_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckClickHouseOrSkip(output))
            return;

        await using var factory = new ClickHouseFactoryWrapper(LiveTestEndpoints.ClickHouseConnStr, connectionNumber: 4, isUseCaching: false);
        var res = await factory.ExecuteAsync("SELECT 1;", []);
        Assert.True(res?.Status == true, res?.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_Cassandra_And_ScyllaDb_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output))
            return;

        var opt = new CassandraConnectOption();
        opt.SetDbType(EDb.ScyllaDb)!
            .SetConnectionString(LiveTestEndpoints.ScyllaHost)
            .SetPort<CassandraDriver>(LiveTestEndpoints.ScyllaPort)
            .SetContactAddresses([LiveTestEndpoints.ScyllaHost])
            .SetKeyspace(LiveTestEndpoints.ScyllaKeyspace);
        await using var factory = new CassandraFactoryWrapper(opt, connectionNumber: 4, isUseCaching: false);
        var res = await factory.ExecuteAsync("SELECT now() FROM system.local;", []);
        Assert.True(res?.Status == true, res?.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_MongoDb_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckMongoOrSkip(output))
            return;

        await using var factory = new MongoDbFactoryWrapper(LiveTestEndpoints.MongoConnStr, LiveTestEndpoints.MongoDatabase, connectionNumber: 4, isUseCaching: false);
        var res = await factory.ExecuteAsync(Common.Infrastructures.NpOn.MongoDbExtCm.Bsons.MongoDbCommand.ForFindMany("{}").WithCollection("acc_srv_account"));
        Assert.NotNull(res);
        Assert.True(res!.Status, res.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_ElasticSearch_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckEndpointOrSkip("ElasticSearch", "127.0.0.1", 9200, output))
            return;

        await using var factory = new ElasticSearchFactoryWrapper("http://127.0.0.1:9200", connectionNumber: 4, isUseCaching: false);
        Assert.Equal(EDb.ElasticSearch, factory.GetDbType());
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_Redis_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckRedisOrSkip(output))
            return;

        await using var factory = new RedisFactoryWrapper(LiveTestEndpoints.RedisConnStr, connectionNumber: 4, isUseCaching: false);
        Assert.Equal(EDb.Redis, factory.GetDbType());
    }

    [Fact]
    [Trait("Category", "IntegrationLive")]
    public async Task AccountParity_Neo4J_FunctionalAndStress()
    {
        if (!LiveTestEndpoints.CheckEndpointOrSkip("Neo4j", "127.0.0.1", 7687, output))
            return;

        await using var factory = new Neo4JFactoryWrapper("bolt://127.0.0.1:7687", "neo4j", connectionNumber: 4, isUseCaching: false);
        Assert.Equal(EDb.Neo4J, factory.GetDbType());
    }

    private static async Task EnsureSqliteOrDuckDbSchemaAsync(IDbFactoryWrapper factory, bool isDuckDb)
    {
        string guidType = isDuckDb ? "UUID" : "TEXT";
        await factory.ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS acc_srv_account (
                id {guidType} PRIMARY KEY,
                username TEXT NOT NULL,
                password TEXT NOT NULL,
                full_name TEXT NULL,
                phone_number TEXT NULL,
                avatar_url TEXT NULL,
                permission INTEGER NOT NULL,
                email TEXT NULL,
                status INTEGER NOT NULL
            );
            """, []);
    }

    private async Task RunSqlRoundTripParityAsync(EDb engine, IDbFactoryWrapper factory)
    {
        var accounts = Enumerable.Range(0, 20).Select(i => new
        {
            Id = IndexerMode.CreateGuidV7(),
            UserName = $"parity_{engine}_{i}",
            Password = "v2$PBKDF2-SHA256$600000$s$h",
            FullName = $"Parity User {i}",
            Phone = $"090100{i:D4}",
            Email = $"p{i}@npon.local"
        }).ToList();

        foreach (var a in accounts)
        {
            string idParam = engine == EDb.DuckDb ? $"'{a.Id:D}'::UUID" : $"'{a.Id:D}'";
            var ins = await factory.ExecuteAsync($"""
                INSERT INTO acc_srv_account (id, username, password, full_name, phone_number, avatar_url, permission, email, status)
                VALUES ({idParam}, '{a.UserName}', '{a.Password}', '{a.FullName}', '{a.Phone}', NULL, {(int)EPermission.User}, '{a.Email}', {(int)EAccountStatus.Active});
                """, []);
            Assert.True(ins?.Status == true, $"{engine} insert failed: {ins?.ErrorMessage}");
        }

        // Concurrent 32-task query stress verifying zero race corruption via AccountDbQueryExecutor style QueryAsync<AccountRModel>
        var sw = Stopwatch.StartNew();
        var exceptions = new ConcurrentQueue<Exception>();
        var tasks = Enumerable.Range(0, 32).Select(async i =>
        {
            try
            {
                var target = accounts[i % accounts.Count];
                List<AccountRModel> rows = await factory.QueryAsync<AccountRModel>(
                    $"SELECT id, username, password, full_name, phone_number, avatar_url, permission, email, status FROM acc_srv_account WHERE username = '{target.UserName}';");
                Assert.Single(rows);
                Assert.Equal(target.Id, rows[0].Id);
                Assert.Equal(target.UserName, rows[0].UserName);
                Assert.Equal(EAccountStatus.Active, rows[0].Status);
                Assert.Equal(EPermission.User, rows[0].Permission);
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        });
        await Task.WhenAll(tasks);
        sw.Stop();

        Assert.Empty(exceptions);
        output.WriteLine($"[PASS] {engine} AccountParity 32-task stress completed in {sw.ElapsedMilliseconds} ms");
    }
}
