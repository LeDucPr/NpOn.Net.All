using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using MicroServices.Tracker.Definitions.NpOn.TrackerEnum;
using MicroServices.Tracker.StorageAdapter.NpOn.TrackerStorageAdapter;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.LocalQueryCatalog;
using NpgsqlTypes;

namespace NpOn.Integration.Tests;

public class V3ServiceIntegrationTests
{
    private static readonly string[] ExpectedAccount21Codes =
    [
        AuthenServiceQueryCode.AccountGetByUsernameOrPhoneNumberOrEmail,
        AuthenServiceQueryCode.AccountGetByUsernameAndPassword,
        AuthenServiceQueryCode.AccountLoginInfoGetByRefreshToken,
        AuthenServiceQueryCode.AccountGetById,
        AuthenServiceQueryCode.AccountGetByIds,
        AuthenServiceQueryCode.AccountLoginInfoGetBySessionId,
        AuthenServiceQueryCode.AccountGetDisabledIds,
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
        AccountPermissionServiceQueryCode.AccountPermissionControllerGetAll,
        AccountPermissionServiceQueryCode.AccountPermissionControllerGetByHostCode,
        AccountGroupServiceCode.AccountGroupGetByGroupIds
    ];

    private static readonly string[] ExpectedTracker3Codes =
    [
        ETrackerQueryCode.SystemLogSearchBySeverity.ToQueryCode(),
        ETrackerQueryCode.SystemLogSearchByTrace.ToQueryCode(),
        ETrackerQueryCode.SystemLogStatsByMinute.ToQueryCode()
    ];

    [Fact]
    public async Task LocalQueryCatalog_AccountService_Loads21PgQueries_ReadOnly_ZeroSidecars_AndTypedParams()
    {
        string sourceDb = LiveTestEndpoints.FindAccountCatalogDbPath();
        Assert.True(File.Exists(sourceDb), $"Missing Account query catalog at '{sourceDb}'.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"npon_v3_acc_cat_{Guid.CreateVersion7():N}");
        Directory.CreateDirectory(tempDir);
        string copiedDb = Path.Combine(tempDir, "account_queries.db");
        File.Copy(sourceDb, copiedDb);

        try
        {
            var services = new ServiceCollection();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ILocalDbParamTypeResolver, PostgresLocalDbParamTypeResolver>());
            services.AddNpOnLocalQueryCatalog(opt =>
            {
                opt.CatalogDbPath = copiedDb;
                opt.ServiceName = "AccountService";
                opt.AutoSeedIfMissing = false;
                opt.ReadOnlyAfterSeed = true;
            });

            await using ServiceProvider sp = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            ILocalQueryCatalogClient catalog = sp.GetRequiredService<ILocalQueryCatalogClient>();
            Assert.Equal(21, catalog.Count);

            // Verify zero SQLite WAL/SHM/Journal sidecars on read-only open
            Assert.False(File.Exists($"{copiedDb}-wal"));
            Assert.False(File.Exists($"{copiedDb}-shm"));
            Assert.False(File.Exists($"{copiedDb}-journal"));

            foreach (string code in ExpectedAccount21Codes)
            {
                var entry = await catalog.GetEntryAsync(code, EDb.Postgres);
                Assert.NotNull(entry);
                Assert.False(string.IsNullOrWhiteSpace(entry!.Query));

                var cmd1 = await catalog.GetExecCommandAsync(code, EDb.Postgres);
                var cmd2 = await catalog.GetExecCommandAsync(code, EDb.Postgres);
                Assert.NotNull(cmd1);
                Assert.NotNull(cmd2);
                INpOnDbCommandParam[] p1 = (cmd1!.Parameters ?? []).ToArray();
                INpOnDbCommandParam[] p2 = (cmd2!.Parameters ?? []).ToArray();
                Assert.Equal(entry.Parameters.Count, p1.Length);

                // Mutating cloned parameter value on cmd1 must not affect cmd2
                if (p1.Length > 0)
                {
                    Assert.NotSame(cmd1.Parameters, cmd2.Parameters);
                    string firstName = p1[0].ParamName;
                    cmd1.AddParameterValue(firstName, "mutated-value-1");
                    Assert.NotEqual("mutated-value-1", p2[0].ParamValue as string);
                }
            }

            // 0-parameter query returns exact Array.Empty<INpOnDbCommandParam>()
            var zeroParamCmd = await catalog.GetExecCommandAsync(
                AccountPermissionServiceQueryCode.AccountPermissionExceptionDeleteOrphaned,
                EDb.Postgres);
            Assert.NotNull(zeroParamCmd);
            Assert.Empty(zeroParamCmd!.Parameters!);

            // Typed NpgsqlDbType resolution on parameterized query (Array|Uuid + Uuid)
            var getByIdsCmd = await catalog.GetExecCommandAsync(AuthenServiceQueryCode.AccountGetByIds, EDb.Postgres);
            Assert.NotNull(getByIdsCmd);
            var idsParam = Assert.Single(getByIdsCmd!.Parameters!);
            var typedIdsParam = Assert.IsAssignableFrom<Common.Extensions.NpOn.CommonDb.DbCommands.NpOnDbCommandParam<NpgsqlDbType>>(idsParam);
            Assert.Equal(NpgsqlDbType.Array | NpgsqlDbType.Uuid, typedIdsParam.ParamType);

            Assert.Null(await catalog.GetExecCommandAsync("non_existent_query_code", EDb.Postgres));
            Assert.Null(await catalog.GetExecCommandAsync(AuthenServiceQueryCode.AccountGetById, EDb.ClickHouse));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalQueryCatalog_TrackerService_Loads3ClickHouseQueries_ReadOnly_ZeroSidecars_AndTypedParams()
    {
        string sourceDb = LiveTestEndpoints.FindTrackerCatalogDbPath();
        Assert.True(File.Exists(sourceDb), $"Missing Tracker query catalog at '{sourceDb}'.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"npon_v3_trk_cat_{Guid.CreateVersion7():N}");
        Directory.CreateDirectory(tempDir);
        string copiedDb = Path.Combine(tempDir, "tracker_queries.db");
        File.Copy(sourceDb, copiedDb);

        try
        {
            var client = new SqliteLocalQueryCatalogClient(
                Options.Create(new LocalQueryCatalogOptions
                {
                    CatalogDbPath = copiedDb,
                    ServiceName = "TrackerService",
                    AutoSeedIfMissing = false,
                    ReadOnlyAfterSeed = true
                }),
                [new ClickHouseLocalDbParamTypeResolver()],
                NullLogger<SqliteLocalQueryCatalogClient>.Instance);

            Assert.Equal(3, client.Count);
            Assert.False(File.Exists($"{copiedDb}-wal"));
            Assert.False(File.Exists($"{copiedDb}-shm"));
            Assert.False(File.Exists($"{copiedDb}-journal"));

            foreach (string code in ExpectedTracker3Codes)
            {
                var cmd = await client.GetExecCommandAsync(code, EDb.ClickHouse);
                Assert.NotNull(cmd);
                Assert.Contains("system_log", cmd!.CommandText, StringComparison.OrdinalIgnoreCase);
                Assert.True(cmd.Parameters!.Count() >= 1);
            }

            var severityCmd = await client.GetExecCommandAsync(
                ETrackerQueryCode.SystemLogSearchBySeverity.ToQueryCode(),
                EDb.ClickHouse);
            Assert.NotNull(severityCmd);
            Assert.Equal(6, severityCmd!.Parameters!.Count());
            var firstTyped = Assert.IsAssignableFrom<Common.Extensions.NpOn.CommonDb.DbCommands.NpOnDbCommandParam<EClickHouseDbType>>(
                severityCmd.Parameters!.First());
            Assert.Equal(EClickHouseDbType.Int32, firstTyped.ParamType);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalQueryCatalog_AutoSeedIfMissing_SeedsFromSeedSql_ThenSwitchesToReadOnlyZeroParamEmpty()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"npon_v3_autoseed_{Guid.CreateVersion7():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "seeded.db");
        string seedSqlPath = Path.Combine(tempDir, "seed.sql");

        await File.WriteAllTextAsync(seedSqlPath, """
            INSERT INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
            VALUES ('01960000-0000-7000-8000-000000000901', 'health_ping', '0-param ping', NULL, 'SELECT 1;', 1, 'TestSvc', 3, 1);
            INSERT INTO local_query_catalog (id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode)
            VALUES ('01960000-0000-7000-8000-000000000902', 'by_two_ids', '2-param test', NULL, 'SELECT * FROM t WHERE a = @a AND b = @b;', 1, 'TestSvc', 3, 1);
            INSERT INTO local_query_param (id, catalog_id, field_name, field_type, field_type_string, order_sort) VALUES
                ('01960000-0000-7000-8001-000000000901', '01960000-0000-7000-8000-000000000901', 'a', 22, 'NpgsqlDbType.Varchar', 0),
                ('01960000-0000-7000-8001-000000000902', '01960000-0000-7000-8000-000000000902', 'b', 9, 'NpgsqlDbType.Integer', 1);
            """.Replace("'01960000-0000-7000-8001-000000000901', '01960000-0000-7000-8000-000000000901'", "'01960000-0000-7000-8001-000000000901', '01960000-0000-7000-8000-000000000902'"));

        try
        {
            var client = new SqliteLocalQueryCatalogClient(
                Options.Create(new LocalQueryCatalogOptions
                {
                    CatalogDbPath = dbPath,
                    SeedSqlPath = seedSqlPath,
                    ServiceName = "TestSvc",
                    AutoSeedIfMissing = true,
                    ReadOnlyAfterSeed = true
                }),
                [new PostgresLocalDbParamTypeResolver()],
                NullLogger<SqliteLocalQueryCatalogClient>.Instance);

            Assert.Equal(2, client.Count);
            Assert.True(File.Exists(dbPath));
            Assert.False(File.Exists($"{dbPath}-wal"));
            Assert.False(File.Exists($"{dbPath}-shm"));

            var pingCmd = await client.GetExecCommandAsync("health_ping", EDb.Postgres);
            Assert.NotNull(pingCmd);
            Assert.Same(Array.Empty<INpOnDbCommandParam>(), pingCmd!.Parameters);

            var twoCmd = await client.GetExecCommandAsync("by_two_ids", EDb.Postgres);
            Assert.NotNull(twoCmd);
            Assert.Equal(2, twoCmd!.Parameters!.Count());
            Assert.All(twoCmd.Parameters!, p => Assert.NotNull(p));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
