using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Numerics;
using Cassandra;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonDb.Results;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.HandleFlow;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.NpOn.CassandraExtCm.Connections;
using Common.Infrastructures.NpOn.CassandraExtCm.Results;
using NpOn.Core.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace NpOn.Core.Tests;

#region Test Models

public sealed record CassandraAllTypesRModel : BaseCtrl
{
    public Guid ColUuid { get; set; }
    public string? ColAscii { get; set; }
    public long ColBigint { get; set; }
    public byte[]? ColBlob { get; set; }
    public bool ColBoolean { get; set; }
    public DateTime ColDate { get; set; }
    public decimal ColDecimal { get; set; }
    public double ColDouble { get; set; }
    public float ColFloat { get; set; }
    public string? ColInet { get; set; }
    public int ColInt { get; set; }
    public short ColSmallint { get; set; }
    public sbyte ColTinyint { get; set; }
    public TimeSpan ColTime { get; set; }
    public DateTimeOffset ColTimestamp { get; set; }
    public Guid ColTimeuuid { get; set; }
    public string? ColText { get; set; }
    public string? ColVarchar { get; set; }
    public string? ColVarint { get; set; }
    public List<string>? ColList { get; set; }
    public HashSet<int>? ColSet { get; set; }
    public Dictionary<string, int>? ColMap { get; set; }
    public TimeSpan ColDuration { get; set; }
    public Tuple<string, int>? ColTuple { get; set; }

    public override Dictionary<string, string>? FieldMap { get; set; }

    public CassandraAllTypesRModel()
    {
        CreateDefaultFieldMapper();
    }

    protected override void FieldMapper()
    {
        FieldMap ??= new(StringComparer.OrdinalIgnoreCase);
        FieldMap[nameof(ColUuid)] = "col_uuid";
        FieldMap[nameof(ColAscii)] = "col_ascii";
        FieldMap[nameof(ColBigint)] = "col_bigint";
        FieldMap[nameof(ColBlob)] = "col_blob";
        FieldMap[nameof(ColBoolean)] = "col_boolean";
        FieldMap[nameof(ColDate)] = "col_date";
        FieldMap[nameof(ColDecimal)] = "col_decimal";
        FieldMap[nameof(ColDouble)] = "col_double";
        FieldMap[nameof(ColFloat)] = "col_float";
        FieldMap[nameof(ColInet)] = "col_inet";
        FieldMap[nameof(ColInt)] = "col_int";
        FieldMap[nameof(ColSmallint)] = "col_smallint";
        FieldMap[nameof(ColTinyint)] = "col_tinyint";
        FieldMap[nameof(ColTime)] = "col_time";
        FieldMap[nameof(ColTimestamp)] = "col_timestamp";
        FieldMap[nameof(ColTimeuuid)] = "col_timeuuid";
        FieldMap[nameof(ColText)] = "col_text";
        FieldMap[nameof(ColVarchar)] = "col_varchar";
        FieldMap[nameof(ColVarint)] = "col_varint";
        FieldMap[nameof(ColList)] = "col_list";
        FieldMap[nameof(ColSet)] = "col_set";
        FieldMap[nameof(ColMap)] = "col_map";
        FieldMap[nameof(ColDuration)] = "col_duration";
        FieldMap[nameof(ColTuple)] = "col_tuple";
    }
}

public sealed record CassandraAllTypesNullableRModel : BaseCtrl
{
    public override Dictionary<string, string>? FieldMap { get; set; }

    public Guid ColUuid { get; set; }
    public string? ColAscii { get; set; }
    public long? ColBigint { get; set; }
    public byte[]? ColBlob { get; set; }
    public bool? ColBoolean { get; set; }
    public DateTime? ColDate { get; set; }
    public decimal? ColDecimal { get; set; }
    public double? ColDouble { get; set; }
    public float? ColFloat { get; set; }
    public string? ColInet { get; set; }
    public int? ColInt { get; set; }
    public short? ColSmallint { get; set; }
    public sbyte? ColTinyint { get; set; }
    public TimeSpan? ColTime { get; set; }
    public DateTimeOffset? ColTimestamp { get; set; }
    public Guid? ColTimeuuid { get; set; }
    public string? ColText { get; set; }
    public string? ColVarchar { get; set; }
    public string? ColVarint { get; set; }
    public List<string>? ColList { get; set; }
    public HashSet<int>? ColSet { get; set; }
    public Dictionary<string, int>? ColMap { get; set; }
    public TimeSpan? ColDuration { get; set; }
    public Tuple<string, int>? ColTuple { get; set; }

    public CassandraAllTypesNullableRModel()
    {
        CreateDefaultFieldMapper();
    }

    protected override void FieldMapper()
    {
        FieldMap ??= new(StringComparer.OrdinalIgnoreCase);
        FieldMap[nameof(ColUuid)] = "col_uuid";
        FieldMap[nameof(ColAscii)] = "col_ascii";
        FieldMap[nameof(ColBigint)] = "col_bigint";
        FieldMap[nameof(ColBlob)] = "col_blob";
        FieldMap[nameof(ColBoolean)] = "col_boolean";
        FieldMap[nameof(ColDate)] = "col_date";
        FieldMap[nameof(ColDecimal)] = "col_decimal";
        FieldMap[nameof(ColDouble)] = "col_double";
        FieldMap[nameof(ColFloat)] = "col_float";
        FieldMap[nameof(ColInet)] = "col_inet";
        FieldMap[nameof(ColInt)] = "col_int";
        FieldMap[nameof(ColSmallint)] = "col_smallint";
        FieldMap[nameof(ColTinyint)] = "col_tinyint";
        FieldMap[nameof(ColTime)] = "col_time";
        FieldMap[nameof(ColTimestamp)] = "col_timestamp";
        FieldMap[nameof(ColTimeuuid)] = "col_timeuuid";
        FieldMap[nameof(ColText)] = "col_text";
        FieldMap[nameof(ColVarchar)] = "col_varchar";
        FieldMap[nameof(ColVarint)] = "col_varint";
        FieldMap[nameof(ColList)] = "col_list";
        FieldMap[nameof(ColSet)] = "col_set";
        FieldMap[nameof(ColMap)] = "col_map";
        FieldMap[nameof(ColDuration)] = "col_duration";
        FieldMap[nameof(ColTuple)] = "col_tuple";
    }
}

#endregion

[Collection("DriverGcBenchmarks")]
public class CassandraDriverExhaustiveTests(ITestOutputHelper output)
{
    private static string ClusterHost => LiveTestEndpoints.ScyllaHost;
    private static int ClusterPort => LiveTestEndpoints.ScyllaPort;
    private static string KeyspaceName => LiveTestEndpoints.ScyllaKeyspace;

    private CassandraConnectOption CreateOption()
    {
        var opt = new CassandraConnectOption();
        opt.SetConnectionString(ClusterHost);
        opt.SetContactAddresses([ClusterHost]);
        opt.SetKeyspace(KeyspaceName);
        opt.SetPort<CassandraDriver>(ClusterPort);
        return opt;
    }

    #region 1. Static Type Caching & Utilities (Mirroring Postgres Tests)

    [Fact]
    public void CassandraCell_StaticTypeCaching_ShouldProduceAccurateDbType()
    {
        var cellInt = CassandraCell<int>.FromCassandra(42, "int", false);
        var cellGuid = CassandraCell<Guid>.FromCassandra(Guid.NewGuid(), "uuid", true);
        var cellString = CassandraCell<string>.FromCassandra("hello", "text", false);
        var cellLong = CassandraCell<long>.FromCassandra(100L, "bigint", false);

        Assert.Equal(DbType.Int32, cellInt.DbType);
        Assert.Equal(42, cellInt.Value);
        Assert.False(cellInt.IsPrimaryKey);

        Assert.Equal(DbType.Guid, cellGuid.DbType);
        Assert.True(cellGuid.IsPrimaryKey);

        Assert.Equal(DbType.String, cellString.DbType);
        Assert.Equal("hello", cellString.Value);

        Assert.Equal(DbType.Int64, cellLong.DbType);
        Assert.Equal(100L, cellLong.Value);
    }

    [Fact]
    public void CassandraUtils_NormalizeForCassandra_ShouldReturnAccurateCassandraDbType()
    {
        var testId = Guid.NewGuid();
        var testDate = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var ip = IPAddress.Parse("127.0.0.1");

        var (valInt, typeInt) = CassandraUtils.NormalizeForCassandra(100);
        var (valGuid, typeGuid) = CassandraUtils.NormalizeForCassandra(testId);
        var (valDate, typeDate) = CassandraUtils.NormalizeForCassandra(testDate);
        var (valStr, typeStr) = CassandraUtils.NormalizeForCassandra("npon");
        var (valIp, typeIp) = CassandraUtils.NormalizeForCassandra(ip);

        Assert.Equal(ECassandraDbType.Int, typeInt);
        Assert.Equal(100, valInt);

        Assert.Equal(ECassandraDbType.Uuid, typeGuid);
        Assert.Equal(testId, valGuid);

        Assert.Equal(ECassandraDbType.Timestamp, typeDate);
        Assert.Equal(testDate, valDate);

        Assert.Equal(ECassandraDbType.Text, typeStr);
        Assert.Equal("npon", valStr);

        Assert.Equal(ECassandraDbType.Inet, typeIp);
        Assert.Equal(ip, valIp);
    }

    [Fact]
    public void CassandraMappingExtensions_CreateRowMapper_ShouldCacheCompiledDelegate()
    {
        var schemaMap = new Dictionary<string, NpOnColumnSchemaInfo>
        {
            ["id"] = new("id", typeof(Guid), "uuid", true),
            ["username"] = new("username", typeof(string), "text", false),
            ["score"] = new("score", typeof(int), "int", false)
        };
        var nameToIndexMap = new Dictionary<string, int>
        {
            ["id"] = 0,
            ["username"] = 1,
            ["score"] = 2
        };

        var mapper1 = CassandraMappingExtensions.GetOrCreateRowMapper(schemaMap, nameToIndexMap);
        var mapper2 = CassandraMappingExtensions.GetOrCreateRowMapper(schemaMap, nameToIndexMap);

        Assert.Same(mapper1, mapper2);

        var expectedId = Guid.NewGuid();
        var rowData = new object[] { expectedId, "kha_banh_scylla", 999 };
        var cells = mapper1(rowData);

        Assert.NotNull(cells);
        Assert.Equal(3, cells.Count);
        Assert.Equal(expectedId, cells["id"].ValueAsObject);
        Assert.Equal("kha_banh_scylla", cells["username"].ValueAsObject);
        Assert.Equal(999, cells["score"].ValueAsObject);
    }

    [Fact]
    public void Cassandra_MultiThreaded_ConcurrentMapping_ShouldBeThreadSafe()
    {
        const int threadCount = 20;
        const int iterationsPerThread = 200;
        var exceptions = new ConcurrentBag<Exception>();

        var schemaMap = new Dictionary<string, NpOnColumnSchemaInfo>
        {
            ["id"] = new("id", typeof(Guid), "uuid", true),
            ["name"] = new("name", typeof(string), "text", false),
            ["count"] = new("count", typeof(int), "int", false)
        };
        var nameToIndexMap = new Dictionary<string, int>
        {
            ["id"] = 0,
            ["name"] = 1,
            ["count"] = 2
        };

        Parallel.For(0, threadCount, threadIdx =>
        {
            try
            {
                var mapper = CassandraMappingExtensions.GetOrCreateRowMapper(schemaMap, nameToIndexMap);
                for (int i = 0; i < iterationsPerThread; i++)
                {
                    var id = Guid.NewGuid();
                    var data = new object[] { id, $"scylla_user_{threadIdx}_{i}", i };
                    var cells = mapper(data);

                    if (!id.Equals(cells["id"].ValueAsObject) ||
                        !$"scylla_user_{threadIdx}_{i}".Equals(cells["name"].ValueAsObject) ||
                        !i.Equals(cells["count"].ValueAsObject))
                    {
                        throw new InvalidOperationException("Data corrupted during concurrent Cassandra mapping");
                    }
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        Assert.Empty(exceptions);
    }

    [Fact]
    public void CassandraMappingExtensions_All22CqlTypes_OfflineIlEmitMapping_ShouldPreserveEveryType()
    {
        var testId = Guid.NewGuid();
        var testTimeUuid = TimeUuid.NewId();
        var testDate = new LocalDate(2026, 11, 19);
        var testTime = new LocalTime(14, 30, 0, 0);
        var testTimestamp = DateTimeOffset.UtcNow;
        var testIp = IPAddress.Parse("10.0.0.42");
        var testBlob = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 };
        var testVarint = BigInteger.Parse("99999999999999999999");
        var testList = new[] { "item1", "item2", "item3" };
        var testSet = new[] { 100, 200, 300 };
        var testMap = new Dictionary<string, int> { ["alpha"] = 1, ["beta"] = 2 };
        var testDuration = new Duration(0, 1, 2_500_000_000L);
        var expectedDuration = TimeSpan.FromDays(1) + TimeSpan.FromTicks(2_500_000_000L / 100);
        var testTuple = Tuple.Create("tier", 42);

        var schemaList = new List<NpOnColumnSchemaInfo>
        {
            new("col_uuid", typeof(Guid), "uuid", true),
            new("col_ascii", typeof(string), "ascii", false),
            new("col_bigint", typeof(long), "bigint", false),
            new("col_blob", typeof(byte[]), "blob", false),
            new("col_boolean", typeof(bool), "boolean", false),
            new("col_date", typeof(LocalDate), "date", false),
            new("col_decimal", typeof(decimal), "decimal", false),
            new("col_double", typeof(double), "double", false),
            new("col_float", typeof(float), "float", false),
            new("col_inet", typeof(IPAddress), "inet", false),
            new("col_int", typeof(int), "int", false),
            new("col_smallint", typeof(short), "smallint", false),
            new("col_tinyint", typeof(sbyte), "tinyint", false),
            new("col_time", typeof(LocalTime), "time", false),
            new("col_timestamp", typeof(DateTimeOffset), "timestamp", false),
            new("col_timeuuid", typeof(TimeUuid), "timeuuid", false),
            new("col_text", typeof(string), "text", false),
            new("col_varchar", typeof(string), "varchar", false),
            new("col_varint", typeof(BigInteger), "varint", false),
            new("col_list", typeof(string[]), "list", false),
            new("col_set", typeof(int[]), "set", false),
            new("col_map", typeof(IDictionary<string, int>), "map", false),
            new("col_duration", typeof(Duration), "duration", false),
            new("col_tuple", typeof(Tuple<string, int>), "tuple", false)
        };

        var cols = new[]
        {
            new CqlColumn { Index = 0, Name = "col_uuid", TypeCode = ColumnTypeCode.Uuid, Type = typeof(Guid) },
            new CqlColumn { Index = 1, Name = "col_ascii", TypeCode = ColumnTypeCode.Ascii, Type = typeof(string) },
            new CqlColumn { Index = 2, Name = "col_bigint", TypeCode = ColumnTypeCode.Bigint, Type = typeof(long) },
            new CqlColumn { Index = 3, Name = "col_blob", TypeCode = ColumnTypeCode.Blob, Type = typeof(byte[]) },
            new CqlColumn { Index = 4, Name = "col_boolean", TypeCode = ColumnTypeCode.Boolean, Type = typeof(bool) },
            new CqlColumn { Index = 5, Name = "col_date", TypeCode = ColumnTypeCode.Date, Type = typeof(LocalDate) },
            new CqlColumn { Index = 6, Name = "col_decimal", TypeCode = ColumnTypeCode.Decimal, Type = typeof(decimal) },
            new CqlColumn { Index = 7, Name = "col_double", TypeCode = ColumnTypeCode.Double, Type = typeof(double) },
            new CqlColumn { Index = 8, Name = "col_float", TypeCode = ColumnTypeCode.Float, Type = typeof(float) },
            new CqlColumn { Index = 9, Name = "col_inet", TypeCode = ColumnTypeCode.Inet, Type = typeof(IPAddress) },
            new CqlColumn { Index = 10, Name = "col_int", TypeCode = ColumnTypeCode.Int, Type = typeof(int) },
            new CqlColumn { Index = 11, Name = "col_smallint", TypeCode = ColumnTypeCode.SmallInt, Type = typeof(short) },
            new CqlColumn { Index = 12, Name = "col_tinyint", TypeCode = ColumnTypeCode.TinyInt, Type = typeof(sbyte) },
            new CqlColumn { Index = 13, Name = "col_time", TypeCode = ColumnTypeCode.Time, Type = typeof(LocalTime) },
            new CqlColumn { Index = 14, Name = "col_timestamp", TypeCode = ColumnTypeCode.Timestamp, Type = typeof(DateTimeOffset) },
            new CqlColumn { Index = 15, Name = "col_timeuuid", TypeCode = ColumnTypeCode.Timeuuid, Type = typeof(TimeUuid) },
            new CqlColumn { Index = 16, Name = "col_text", TypeCode = ColumnTypeCode.Text, Type = typeof(string) },
            new CqlColumn { Index = 17, Name = "col_varchar", TypeCode = ColumnTypeCode.Varchar, Type = typeof(string) },
            new CqlColumn { Index = 18, Name = "col_varint", TypeCode = ColumnTypeCode.Varint, Type = typeof(BigInteger) },
            new CqlColumn { Index = 19, Name = "col_list", TypeCode = ColumnTypeCode.List, Type = typeof(string[]) },
            new CqlColumn { Index = 20, Name = "col_set", TypeCode = ColumnTypeCode.Set, Type = typeof(int[]) },
            new CqlColumn { Index = 21, Name = "col_map", TypeCode = ColumnTypeCode.Map, Type = typeof(IDictionary<string, int>) },
            new CqlColumn { Index = 22, Name = "col_duration", TypeCode = ColumnTypeCode.Duration, Type = typeof(Duration) },
            new CqlColumn { Index = 23, Name = "col_tuple", TypeCode = ColumnTypeCode.Tuple, Type = typeof(Tuple<string, int>) }
        };

        var colIndexes = cols.ToDictionary(c => c.Name, c => c.Index, StringComparer.OrdinalIgnoreCase);
        var rowCtor = typeof(Row).GetConstructor(
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            null,
            [typeof(object[]), typeof(CqlColumn[]), typeof(Dictionary<string, int>)],
            null)!;

        var cqlRow = (Row)rowCtor.Invoke([
            new object?[]
            {
                testId, "ascii_val", 123456789012345L, testBlob, true,
                testDate, 9876.54321m, 3.1415926535, 2.71828f, testIp,
                777, (short)32000, (sbyte)120, testTime, testTimestamp,
                testTimeUuid, "Sample Text Content", "Varchar Value", testVarint, testList, testSet, testMap,
                testDuration, testTuple
            },
            cols,
            colIndexes
        ]);

        var normalizer = typeof(CassandraUtils).GetMethod(nameof(CassandraUtils.NormalizeCassandraValue));
        var arrayMapper = CassandraMappingExtensions.GetOrCreateArrayRowMapper(schemaList, normalizer);
        object[] flatRow = arrayMapper(cqlRow);

        var normalizedSchemaMap = schemaList.ToDictionary(
            s => s.ColumnName,
            s => s.ColumnName switch
            {
                "col_date" => new NpOnColumnSchemaInfo(s.ColumnName, typeof(DateTime), s.ProviderDataTypeName, s.IsPrimaryKey),
                "col_time" => new NpOnColumnSchemaInfo(s.ColumnName, typeof(TimeSpan), s.ProviderDataTypeName, s.IsPrimaryKey),
                "col_timeuuid" => new NpOnColumnSchemaInfo(s.ColumnName, typeof(Guid), s.ProviderDataTypeName, s.IsPrimaryKey),
                "col_duration" => new NpOnColumnSchemaInfo(s.ColumnName, typeof(TimeSpan), s.ProviderDataTypeName, s.IsPrimaryKey),
                _ => s
            },
            StringComparer.OrdinalIgnoreCase);
        var rowMapper = CassandraMappingExtensions.GetOrCreateRowMapper(normalizedSchemaMap, colIndexes);
        var cells = rowMapper(flatRow);
        var table = new MockTableWrapper([new MockRowWrapper(new Dictionary<string, INpOnCell>(cells))]);

        var model = table.ToFirstOrDefault<CassandraAllTypesRModel>();
        Assert.NotNull(model);
        Assert.Equal(testId, model.ColUuid);
        Assert.Equal("ascii_val", model.ColAscii);
        Assert.Equal(123456789012345L, model.ColBigint);
        Assert.Equal(testBlob, model.ColBlob);
        Assert.True(model.ColBoolean);
        Assert.Equal(new DateTime(2026, 11, 19), model.ColDate);
        Assert.Equal(9876.54321m, model.ColDecimal);
        Assert.Equal(3.1415926535, model.ColDouble, precision: 8);
        Assert.Equal(2.71828f, model.ColFloat, precision: 4);
        Assert.Equal("10.0.0.42", model.ColInet);
        Assert.Equal(777, model.ColInt);
        Assert.Equal((short)32000, model.ColSmallint);
        Assert.Equal((sbyte)120, model.ColTinyint);
        Assert.Equal(testTime.Hour, model.ColTime.Hours);
        Assert.Equal((Guid)testTimeUuid, model.ColTimeuuid);
        Assert.Equal("Sample Text Content", model.ColText);
        Assert.Equal("Varchar Value", model.ColVarchar);
        Assert.Equal(testVarint.ToString(), model.ColVarint);
        Assert.Equal(["item1", "item2", "item3"], model.ColList!);
        Assert.True(model.ColSet!.SetEquals([100, 200, 300]));
        Assert.Equal(1, model.ColMap!["alpha"]);
        Assert.Equal(2, model.ColMap["beta"]);
        Assert.Equal(expectedDuration, model.ColDuration);
        Assert.Equal(testTuple, model.ColTuple);
    }

    #endregion

    #region 2. High Concurrency & Stress Queries (Mirroring Postgres AuthenticationFlowTests)

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationScylla")]
    public async Task Cassandra_AccountQuery_ShouldSucceed100TimesWithoutFailure()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        string cql = $"SELECT id, username, password, full_name, email, phone_number, status FROM {KeyspaceName}.acc_srv_account LIMIT 1;";

        for (int i = 0; i < 100; i++)
        {
            var cmd = new NpOnDbCommand(EDb.Cassandra, cql);
            var result = await driver.Execute(cmd);

            Assert.NotNull(result);
            Assert.True(result.Status);

            var account = result.ToFirstOrDefault<TestAccountRModel>();
            Assert.NotNull(account);
            Assert.NotEqual(Guid.Empty, account.Id);
            Assert.NotEmpty(account.UserName);
        }

        output.WriteLine("[PASS] Cassandra_AccountQuery_ShouldSucceed100TimesWithoutFailure 100/100");
        await driver.DisconnectAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationScylla")]
    public async Task Cassandra_AccountQuery_Concurrent50Tasks_ShouldAllSucceed()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        string cql = $"SELECT id, username, password, full_name, email, phone_number, status FROM {KeyspaceName}.acc_srv_account LIMIT 1;";

        var tasks = Enumerable.Range(0, 50).Select(async _ =>
        {
            var cmd = new NpOnDbCommand(EDb.Cassandra, cql);
            var result = await driver.Execute(cmd);

            Assert.NotNull(result);
            Assert.True(result.Status);

            var account = result.ToFirstOrDefault<TestAccountRModel>();
            Assert.NotNull(account);
            Assert.NotEqual(Guid.Empty, account.Id);
            Assert.NotEmpty(account.UserName);
        });

        await Task.WhenAll(tasks);
        output.WriteLine("[PASS] Cassandra_AccountQuery_Concurrent50Tasks_ShouldAllSucceed 50/50");
        await driver.DisconnectAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationScylla")]
    public async Task CassandraDriver_BulkInsertAsync_And_Cleanup_ShouldSucceed()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        await using var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var rows = ids.Select((id, idx) => new object?[]
        {
            id,
            $"bulk_scylla_{idx}_{id:N}"[..24],
            "bulk_pw",
            $"Bulk User {idx}",
            (int)ETestAccountStatus.Active
        }).ToArray();

        var bulkRes = await driver.BulkInsertAsync(
            $"{KeyspaceName}.acc_srv_account",
            ["id", "username", "password", "full_name", "status"],
            rows);
        Assert.True(bulkRes.Status);

        var verifyRes = await driver.Execute(new NpOnDbCommand(
            EDb.Cassandra,
            $"SELECT id, username, full_name, status FROM {KeyspaceName}.acc_srv_account WHERE id = ?;",
            [new NpOnDbCommandParam<ECassandraDbType>("id", ids[0], ECassandraDbType.Uuid)]));
        Assert.True(verifyRes.Status);
        var fetched = verifyRes.ToFirstOrDefault<TestAccountRModel>();
        Assert.NotNull(fetched);
        Assert.Equal("Bulk User 0", fetched!.FullName);

        foreach (var id in ids)
        {
            await driver.Execute(new NpOnDbCommand(
                EDb.Cassandra,
                $"DELETE FROM {KeyspaceName}.acc_srv_account WHERE id = ?;",
                [new NpOnDbCommandParam<ECassandraDbType>("id", id, ECassandraDbType.Uuid)]));
        }
    }

    #endregion

    #region 3. Full Data Types Live Cluster Verification (All 22 CQL Types)

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationScylla")]
    public async Task CassandraDriver_AllDataTypes_NonNullValues_ShouldInsertQueryAndMapSuccessfully()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        var testId = Guid.NewGuid();
        var testTimeUuid = TimeUuid.NewId();
        var testDate = new LocalDate(2026, 11, 19);
        var testTime = new LocalTime(14, 30, 0, 0);
        var testTimestamp = DateTimeOffset.UtcNow;
        var testIp = IPAddress.Parse("10.0.0.42");
        var testBlob = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 };
        var testVarint = BigInteger.Parse("99999999999999999999");
        var testList = new List<string> { "item1", "item2", "item3" };
        var testSet = new HashSet<int> { 100, 200, 300 };
        var testMap = new Dictionary<string, int> { ["alpha"] = 1, ["beta"] = 2 };

        var insertCql = $@"
INSERT INTO {KeyspaceName}.test_all_types (
    col_uuid, col_ascii, col_bigint, col_blob, col_boolean,
    col_date, col_decimal, col_double, col_float, col_inet,
    col_int, col_smallint, col_tinyint, col_time, col_timestamp,
    col_timeuuid, col_text, col_varchar, col_varint, col_list, col_set, col_map
) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);";

        var insertCmd = new NpOnDbCommand(
            EDb.Cassandra,
            insertCql,
            [
                new NpOnDbCommandParam<ECassandraDbType>("col_uuid", testId, ECassandraDbType.Uuid),
                new NpOnDbCommandParam<ECassandraDbType>("col_ascii", "ascii_val", ECassandraDbType.Ascii),
                new NpOnDbCommandParam<ECassandraDbType>("col_bigint", 123456789012345L, ECassandraDbType.Bigint),
                new NpOnDbCommandParam<ECassandraDbType>("col_blob", testBlob, ECassandraDbType.Blob),
                new NpOnDbCommandParam<ECassandraDbType>("col_boolean", true, ECassandraDbType.Boolean),
                new NpOnDbCommandParam<ECassandraDbType>("col_date", testDate, ECassandraDbType.Date),
                new NpOnDbCommandParam<ECassandraDbType>("col_decimal", 9876.54321m, ECassandraDbType.Decimal),
                new NpOnDbCommandParam<ECassandraDbType>("col_double", 3.1415926535, ECassandraDbType.Double),
                new NpOnDbCommandParam<ECassandraDbType>("col_float", 2.71828f, ECassandraDbType.Float),
                new NpOnDbCommandParam<ECassandraDbType>("col_inet", testIp, ECassandraDbType.Inet),
                new NpOnDbCommandParam<ECassandraDbType>("col_int", 777, ECassandraDbType.Int),
                new NpOnDbCommandParam<ECassandraDbType>("col_smallint", (short)32000, ECassandraDbType.SmallInt),
                new NpOnDbCommandParam<ECassandraDbType>("col_tinyint", (sbyte)120, ECassandraDbType.TinyInt),
                new NpOnDbCommandParam<ECassandraDbType>("col_time", testTime, ECassandraDbType.Time),
                new NpOnDbCommandParam<ECassandraDbType>("col_timestamp", testTimestamp, ECassandraDbType.Timestamp),
                new NpOnDbCommandParam<ECassandraDbType>("col_timeuuid", testTimeUuid, ECassandraDbType.Timeuuid),
                new NpOnDbCommandParam<ECassandraDbType>("col_text", "Sample Text Content", ECassandraDbType.Text),
                new NpOnDbCommandParam<ECassandraDbType>("col_varchar", "Varchar Value", ECassandraDbType.Varchar),
                new NpOnDbCommandParam<ECassandraDbType>("col_varint", testVarint, ECassandraDbType.Varint),
                new NpOnDbCommandParam<ECassandraDbType>("col_list", testList, ECassandraDbType.List),
                new NpOnDbCommandParam<ECassandraDbType>("col_set", testSet, ECassandraDbType.Set),
                new NpOnDbCommandParam<ECassandraDbType>("col_map", testMap, ECassandraDbType.Map)
            ]);

        var insertRes = await driver.Execute(insertCmd);
        Assert.True(insertRes.Status);
        output.WriteLine($"[PASS] Inserted all 22 CQL data types with PK={testId}");

        var selectCql = $"SELECT * FROM {KeyspaceName}.test_all_types WHERE col_uuid = ?;";
        var selectCmd = new NpOnDbCommand(
            EDb.Cassandra,
            selectCql,
            [new NpOnDbCommandParam<ECassandraDbType>("col_uuid", testId, ECassandraDbType.Uuid)]);

        var selectRes = await driver.Execute(selectCmd);
        Assert.True(selectRes.Status);

        var model = selectRes.ToFirstOrDefault<CassandraAllTypesRModel>();
        Assert.NotNull(model);

        Assert.Equal(testId, model.ColUuid);
        Assert.Equal("ascii_val", model.ColAscii);
        Assert.Equal(123456789012345L, model.ColBigint);
        Assert.Equal(testBlob, model.ColBlob);
        Assert.True(model.ColBoolean);
        Assert.Equal(new DateTime(2026, 11, 19), model.ColDate);
        Assert.Equal(9876.54321m, model.ColDecimal);
        Assert.Equal(3.1415926535, model.ColDouble, precision: 8);
        Assert.Equal(2.71828f, model.ColFloat, precision: 4);
        Assert.Equal("10.0.0.42", model.ColInet);
        Assert.Equal(777, model.ColInt);
        Assert.Equal((short)32000, model.ColSmallint);
        Assert.Equal((sbyte)120, model.ColTinyint);
        Assert.Equal(testTime.Hour, model.ColTime.Hours);
        Assert.Equal((Guid)testTimeUuid, model.ColTimeuuid);
        Assert.Equal("Sample Text Content", model.ColText);
        Assert.Equal("Varchar Value", model.ColVarchar);
        Assert.Equal(testVarint.ToString(), model.ColVarint);

        Assert.NotNull(model.ColList);
        Assert.Equal(["item1", "item2", "item3"], model.ColList);

        Assert.NotNull(model.ColSet);
        Assert.True(model.ColSet.SetEquals([100, 200, 300]));

        Assert.NotNull(model.ColMap);
        Assert.Equal(1, model.ColMap["alpha"]);
        Assert.Equal(2, model.ColMap["beta"]);

        var deleteCmd = new NpOnDbCommand(
            EDb.Cassandra,
            $"DELETE FROM {KeyspaceName}.test_all_types WHERE col_uuid = ?;",
            [new NpOnDbCommandParam<ECassandraDbType>("col_uuid", testId, ECassandraDbType.Uuid)]);
        var delRes = await driver.Execute(deleteCmd);
        Assert.True(delRes.Status);

        await driver.DisconnectAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationScylla")]
    public async Task CassandraDriver_AllDataTypes_NullValues_ShouldHandleSafelyWithoutException()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        var nullTestId = Guid.NewGuid();

        var insertNullCql = $"INSERT INTO {KeyspaceName}.test_all_types (col_uuid) VALUES (?);";
        var insertNullCmd = new NpOnDbCommand(
            EDb.Cassandra,
            insertNullCql,
            [new NpOnDbCommandParam<ECassandraDbType>("col_uuid", nullTestId, ECassandraDbType.Uuid)]);

        var insertRes = await driver.Execute(insertNullCmd);
        Assert.True(insertRes.Status);

        var selectCql = $"SELECT * FROM {KeyspaceName}.test_all_types WHERE col_uuid = ?;";
        var selectCmd = new NpOnDbCommand(
            EDb.Cassandra,
            selectCql,
            [new NpOnDbCommandParam<ECassandraDbType>("col_uuid", nullTestId, ECassandraDbType.Uuid)]);

        var selectRes = await driver.Execute(selectCmd);
        Assert.True(selectRes.Status);

        var nullModel = selectRes.ToFirstOrDefault<CassandraAllTypesNullableRModel>();
        Assert.NotNull(nullModel);

        Assert.Equal(nullTestId, nullModel.ColUuid);
        Assert.Null(nullModel.ColAscii);
        Assert.Null(nullModel.ColBigint);
        Assert.Null(nullModel.ColBlob);
        Assert.Null(nullModel.ColBoolean);
        Assert.Null(nullModel.ColDate);
        Assert.Null(nullModel.ColDecimal);
        Assert.Null(nullModel.ColDouble);
        Assert.Null(nullModel.ColFloat);
        Assert.Null(nullModel.ColInet);
        Assert.Null(nullModel.ColInt);
        Assert.Null(nullModel.ColSmallint);
        Assert.Null(nullModel.ColTinyint);
        Assert.Null(nullModel.ColTime);
        Assert.Null(nullModel.ColTimestamp);
        Assert.Null(nullModel.ColTimeuuid);
        Assert.Null(nullModel.ColText);
        Assert.Null(nullModel.ColVarchar);
        Assert.Null(nullModel.ColVarint);
        Assert.Null(nullModel.ColList);
        Assert.Null(nullModel.ColSet);
        Assert.Null(nullModel.ColMap);

        var deleteCmd = new NpOnDbCommand(
            EDb.Cassandra,
            $"DELETE FROM {KeyspaceName}.test_all_types WHERE col_uuid = ?;",
            [new NpOnDbCommandParam<ECassandraDbType>("col_uuid", nullTestId, ECassandraDbType.Uuid)]);
        await driver.Execute(deleteCmd);

        await driver.DisconnectAsync();
    }

    #endregion

    #region 4. Dynamic IL Emit Mapping Performance Benchmark (10,000 iterations)

    [Fact]
    public void Cassandra_DynamicIL_RowMapper_Benchmark_10000Iterations_ShouldExceed10kOpsAndZeroGCLeak()
    {
        const int iterations = 10000;
        var schemaMap = new Dictionary<string, NpOnColumnSchemaInfo>
        {
            ["id"] = new("id", typeof(Guid), "uuid", true),
            ["username"] = new("username", typeof(string), "text", false),
            ["password"] = new("password", typeof(string), "text", false),
            ["full_name"] = new("full_name", typeof(string), "text", false),
            ["email"] = new("email", typeof(string), "text", false),
            ["phone_number"] = new("phone_number", typeof(string), "text", false),
            ["status"] = new("status", typeof(int), "int", false)
        };
        var nameToIndexMap = new Dictionary<string, int>
        {
            ["id"] = 0,
            ["username"] = 1,
            ["password"] = 2,
            ["full_name"] = 3,
            ["email"] = 4,
            ["phone_number"] = 5,
            ["status"] = 6
        };

        var mapper = CassandraMappingExtensions.GetOrCreateRowMapper(schemaMap, nameToIndexMap);
        var expectedId = Guid.NewGuid();
        var rowData = new object[]
        {
            expectedId,
            "test_bench_user",
            "hashed_pwd_123",
            "Nguyen Van Test",
            "test@npon.vn",
            "0901234567",
            1
        };

        for (int i = 0; i < 200; i++)
        {
            _ = mapper(rowData);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int initialGen0 = GC.CollectionCount(0);
        int initialGen1 = GC.CollectionCount(1);
        int initialGen2 = GC.CollectionCount(2);
        long initialMemory = GC.GetTotalMemory(false);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            var cells = mapper(rowData);
            if (cells.Count != 7)
            {
                throw new InvalidOperationException("Mapping output corrupted during benchmark loop");
            }
        }
        sw.Stop();

        int finalGen0 = GC.CollectionCount(0) - initialGen0;
        int finalGen1 = GC.CollectionCount(1) - initialGen1;
        int finalGen2 = GC.CollectionCount(2) - initialGen2;
        long finalMemory = GC.GetTotalMemory(false);
        double memDeltaKb = Math.Round((finalMemory - initialMemory) / 1024.0, 2);
        double opsPerSec = Math.Round(iterations / (sw.Elapsed.TotalMilliseconds / 1000.0), 0);

        output.WriteLine($"[BENCHMARK] Cassandra Dynamic IL RowMapper ({iterations:N0} iterations): {sw.Elapsed.TotalMilliseconds:F2} ms | {opsPerSec:N0} ops/s | Gen0={finalGen0}, Gen1={finalGen1}, Gen2={finalGen2} | MemDelta={memDeltaKb} KB");

        Assert.Equal(0, finalGen2);
        Assert.InRange(finalGen1, 0, 2);
        Assert.True(opsPerSec >= 10000, $"Throughput {opsPerSec} ops/sec is below required 10,000 ops/sec");
    }

    [Fact]
    public void Cassandra_DynamicIL_ObjectMapping_Benchmark_10000Iterations_ShouldHaveHighThroughputAndZeroGCLeak()
    {
        const int iterations = 10000;
        var expectedId = Guid.NewGuid();
        var cells = new Dictionary<string, INpOnCell>
        {
            ["id"] = CassandraCell<Guid>.FromCassandra(expectedId, "uuid", true),
            ["username"] = CassandraCell<string>.FromCassandra("bench_account", "text", false),
            ["password"] = CassandraCell<string>.FromCassandra("p@ssword", "text", false),
            ["full_name"] = CassandraCell<string>.FromCassandra("Bench Account Name", "text", false),
            ["email"] = CassandraCell<string>.FromCassandra("bench@npon.vn", "text", false),
            ["phone_number"] = CassandraCell<string>.FromCassandra("0987654321", "text", false),
            ["status"] = CassandraCell<int>.FromCassandra((int)ETestAccountStatus.Active, "int", false),
            ["permission"] = CassandraCell<int>.FromCassandra((int)ETestPermission.Administrator, "int", false)
        };

        var rowWrapper = new MockRowWrapper(cells);
        var table = new MockTableWrapper([rowWrapper]);

        for (int i = 0; i < 200; i++)
        {
            _ = table.ToList<TestAccountRModel>();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int initialGen0 = GC.CollectionCount(0);
        int initialGen1 = GC.CollectionCount(1);
        int initialGen2 = GC.CollectionCount(2);
        long initialMemory = GC.GetTotalMemory(false);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            var list = table.ToList<TestAccountRModel>();
            if (list == null || list.Count != 1 || list[0]!.Id != expectedId)
            {
                throw new InvalidOperationException("Mapped object data invalid during benchmark");
            }
        }
        sw.Stop();

        int finalGen0 = GC.CollectionCount(0) - initialGen0;
        int finalGen1 = GC.CollectionCount(1) - initialGen1;
        int finalGen2 = GC.CollectionCount(2) - initialGen2;
        long finalMemory = GC.GetTotalMemory(false);
        double memDeltaKb = Math.Round((finalMemory - initialMemory) / 1024.0, 2);
        double opsPerSec = Math.Round(iterations / (sw.Elapsed.TotalMilliseconds / 1000.0), 0);

        output.WriteLine($"[BENCHMARK] Cassandra Dynamic IL Object Mapper ({iterations:N0} iterations): {sw.Elapsed.TotalMilliseconds:F2} ms | {opsPerSec:N0} ops/s | Gen0={finalGen0}, Gen1={finalGen1}, Gen2={finalGen2} | MemDelta={memDeltaKb} KB");

        Assert.Equal(0, finalGen2);
        Assert.InRange(finalGen1, 0, 2);
        Assert.True(opsPerSec >= 10000, $"Throughput {opsPerSec} ops/sec is below 10,000 ops/sec");
    }

    [Fact]
    public void CassandraMappingExtensions_CreateArrayRowMapper_NullAndTombstoneValueTypes_ShouldYieldNullWithoutNullReferenceException()
    {
        var cols = new[]
        {
            new CqlColumn { Index = 0, Name = "col_int", TypeCode = ColumnTypeCode.Int, Type = typeof(int) },
            new CqlColumn { Index = 1, Name = "col_uuid", TypeCode = ColumnTypeCode.Uuid, Type = typeof(Guid) },
            new CqlColumn { Index = 2, Name = "col_bool", TypeCode = ColumnTypeCode.Boolean, Type = typeof(bool) },
            new CqlColumn { Index = 3, Name = "col_text", TypeCode = ColumnTypeCode.Text, Type = typeof(string) }
        };
        var colIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["col_int"] = 0,
            ["col_uuid"] = 1,
            ["col_bool"] = 2,
            ["col_text"] = 3
        };

        var schemas = new List<NpOnColumnSchemaInfo>
        {
            new("col_int", typeof(int), "int", false),
            new("col_uuid", typeof(Guid), "uuid", true),
            new("col_bool", typeof(bool), "boolean", false),
            new("col_text", typeof(string), "text", false)
        };

        var rowCtor = typeof(Row).GetConstructor(
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            null,
            [typeof(object[]), typeof(CqlColumn[]), typeof(Dictionary<string, int>)],
            null)!;

        var tombstoneRow = (Row)rowCtor.Invoke([
            new object?[] { null, null, null, "alive" },
            cols,
            colIndexes
        ]);

        var mapperRaw = CassandraMappingExtensions.GetOrCreateArrayRowMapper(schemas);
        object[] rawValues = mapperRaw(tombstoneRow);

        Assert.Equal(4, rawValues.Length);
        Assert.Null(rawValues[0]);
        Assert.Null(rawValues[1]);
        Assert.Null(rawValues[2]);
        Assert.Equal("alive", rawValues[3]);

        var normalizer = typeof(CassandraUtils).GetMethod(nameof(CassandraUtils.NormalizeCassandraValue));
        var mapperNormalized = CassandraMappingExtensions.GetOrCreateArrayRowMapper(schemas, normalizer);
        object[] normalizedValues = mapperNormalized(tombstoneRow);

        Assert.Null(normalizedValues[0]);
        Assert.Null(normalizedValues[1]);
        Assert.Null(normalizedValues[2]);
        Assert.Equal("alive", normalizedValues[3]);

        var expectedGuid = Guid.NewGuid();
        var populatedRow = (Row)rowCtor.Invoke([
            new object?[] { 42, expectedGuid, true, "ok" },
            cols,
            colIndexes
        ]);
        object[] populated = mapperNormalized(populatedRow);
        Assert.Equal(42, populated[0]);
        Assert.Equal(expectedGuid, populated[1]);
        Assert.Equal(true, populated[2]);
        Assert.Equal("ok", populated[3]);
    }

    [Fact]
    public void CassandraMappingExtensions_SwappedColumnIndices_And_ProviderType_MustReturnSeparateDelegates()
    {
        var schemaText = new Dictionary<string, NpOnColumnSchemaInfo>
        {
            ["col_a"] = new("col_a", typeof(string), "text", true),
            ["col_b"] = new("col_b", typeof(string), "text", false)
        };
        var mapOrder1 = new Dictionary<string, int> { ["col_a"] = 0, ["col_b"] = 1 };
        var mapOrder2 = new Dictionary<string, int> { ["col_a"] = 1, ["col_b"] = 0 };
        object[] row = ["VAL_AT_0", "VAL_AT_1"];

        var col1 = CassandraMappingExtensions.GetOrCreateColumnMapper("col_a", schemaText, mapOrder1);
        var col2 = CassandraMappingExtensions.GetOrCreateColumnMapper("col_a", schemaText, mapOrder2);
        Assert.NotSame(col1, col2);
        Assert.Equal("VAL_AT_0", col1([row])[0].ValueAsObject);
        Assert.Equal("VAL_AT_1", col2([row])[0].ValueAsObject);

        var rm1 = CassandraMappingExtensions.GetOrCreateRowMapper(schemaText, mapOrder1);
        var rm2 = CassandraMappingExtensions.GetOrCreateRowMapper(schemaText, mapOrder2);
        Assert.NotSame(rm1, rm2);
        Assert.Equal("VAL_AT_0", rm1(row)["col_a"].ValueAsObject);
        Assert.Equal("VAL_AT_1", rm2(row)["col_a"].ValueAsObject);

        var listText = new List<NpOnColumnSchemaInfo>
        {
            new("col_a", typeof(string), "text", true)
        };
        var listAscii = new List<NpOnColumnSchemaInfo>
        {
            new("col_a", typeof(string), "ascii", true)
        };
        var arr1 = CassandraMappingExtensions.GetOrCreateArrayRowMapper(listText);
        var arr2 = CassandraMappingExtensions.GetOrCreateArrayRowMapper(listAscii);
        Assert.NotSame(arr1, arr2);
    }

    #endregion
}
