using System.Diagnostics;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.NpOn.CassandraExtCm.Connections;
using NpOn.Core.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace NpOn.Core.Tests;

[Trait("Category", "Integration")]
[Trait("Category", "IntegrationLive")]
[Trait("Category", "IntegrationScylla")]
public class ScyllaClusterDriverTests(ITestOutputHelper output)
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

    [Fact]
    public async Task ScyllaDriver_ConnectAsync_ShouldEstablishValidClusterSession()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);

        await driver.ConnectAsync(CancellationToken.None);

        Assert.True(driver.IsValidSession);
        output.WriteLine($"[PASS] Connected to ScyllaDB at {ClusterHost}:{ClusterPort}, Keyspace: {KeyspaceName}");

        await driver.DisconnectAsync();
    }

    [Fact]
    public async Task ScyllaDriver_QueryAccounts_ShouldReturnRealRecordsFromCluster()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        var command = new NpOnDbCommand(
            EDb.Cassandra,
            $"SELECT id, username, password, full_name, email, phone_number, status FROM {KeyspaceName}.acc_srv_account LIMIT 10;");

        INpOnWrapperResult result = await driver.Execute(command);

        Assert.True(result.Status);

        var accounts = result.ToList<TestAccountRModel>();
        Assert.NotNull(accounts);
        Assert.NotEmpty(accounts);

        output.WriteLine($"[PASS] Read {accounts.Count} records from {KeyspaceName}.acc_srv_account");
        foreach (var acc in accounts.Take(3))
        {
            output.WriteLine($" - Account: Id={acc.Id}, Username={acc.UserName}, FullName={acc.FullName}, Phone={acc.PhoneNumber}, Status={acc.Status}");
        }

        await driver.DisconnectAsync();
    }

    [Fact]
    public async Task ScyllaDriver_CrudOperations_ShouldSucceedOnCluster()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        var testId = Guid.NewGuid();
        var testUsername = $"test_bot_{testId:N}".Substring(0, 16);

        var insertCmd = new NpOnDbCommand(
            EDb.Cassandra,
            $"INSERT INTO {KeyspaceName}.acc_srv_account (id, username, password, full_name, phone_number, status, created_at, updated_at) " +
            "VALUES (?, ?, ?, ?, ?, ?, toTimestamp(now()), toTimestamp(now()));",
            [
                new NpOnDbCommandParam<ECassandraDbType>("id", testId, ECassandraDbType.Uuid),
                new NpOnDbCommandParam<ECassandraDbType>("username", testUsername, ECassandraDbType.Text),
                new NpOnDbCommandParam<ECassandraDbType>("password", "test_hash_secret", ECassandraDbType.Text),
                new NpOnDbCommandParam<ECassandraDbType>("full_name", "Test Agent AI", ECassandraDbType.Text),
                new NpOnDbCommandParam<ECassandraDbType>("phone_number", "0999888777", ECassandraDbType.Text),
                new NpOnDbCommandParam<ECassandraDbType>("status", (int)ETestAccountStatus.Active, ECassandraDbType.Int)
            ]);

        var insertResult = await driver.Execute(insertCmd);
        Assert.True(insertResult.Status);

        var selectCmd = new NpOnDbCommand(
            EDb.Cassandra,
            $"SELECT id, username, password, full_name, phone_number, status FROM {KeyspaceName}.acc_srv_account WHERE id = ?;",
            [new NpOnDbCommandParam<ECassandraDbType>("id", testId, ECassandraDbType.Uuid)]);

        var selectResult = await driver.Execute(selectCmd);
        Assert.True(selectResult.Status);
        var fetched = selectResult.ToFirstOrDefault<TestAccountRModel>();
        Assert.NotNull(fetched);
        Assert.Equal(testUsername, fetched.UserName);
        Assert.Equal("Test Agent AI", fetched.FullName);

        var updateCmd = new NpOnDbCommand(
            EDb.Cassandra,
            $"UPDATE {KeyspaceName}.acc_srv_account SET full_name = ?, status = ? WHERE id = ?;",
            [
                new NpOnDbCommandParam<ECassandraDbType>("full_name", "Test Agent AI Updated", ECassandraDbType.Text),
                new NpOnDbCommandParam<ECassandraDbType>("status", (int)ETestAccountStatus.Inactive, ECassandraDbType.Int),
                new NpOnDbCommandParam<ECassandraDbType>("id", testId, ECassandraDbType.Uuid)
            ]);

        var updateResult = await driver.Execute(updateCmd);
        Assert.True(updateResult.Status);

        var deleteCmd = new NpOnDbCommand(
            EDb.Cassandra,
            $"DELETE FROM {KeyspaceName}.acc_srv_account WHERE id = ?;",
            [new NpOnDbCommandParam<ECassandraDbType>("id", testId, ECassandraDbType.Uuid)]);

        var deleteResult = await driver.Execute(deleteCmd);
        Assert.True(deleteResult.Status);

        await driver.DisconnectAsync();
    }

    [Fact]
    public async Task ScyllaDriver_RealWorldPerformance_PointLookupBenchmark()
    {
        if (!LiveTestEndpoints.CheckScyllaOrSkip(output)) return;

        await LiveTestEndpoints.EnsureScyllaSchemaAndSeedAsync();
        var option = CreateOption();
        var driver = new CassandraDriver(option);
        await driver.ConnectAsync(CancellationToken.None);

        var seedCmd = new NpOnDbCommand(EDb.Cassandra, $"SELECT id, username, password FROM {KeyspaceName}.acc_srv_account LIMIT 100;");
        var seedResult = await driver.Execute(seedCmd);
        Assert.True(seedResult.Status);
        var sampleIds = seedResult.ToList<TestAccountRModel>()?.Select(a => a.Id).ToList();
        Assert.NotNull(sampleIds);
        Assert.NotEmpty(sampleIds);

        const int iterations = 1000;
        var latencies = new List<double>(iterations);
        var swTotal = Stopwatch.StartNew();

        for (int i = 0; i < iterations; i++)
        {
            var targetId = sampleIds[i % sampleIds.Count];
            var queryCmd = new NpOnDbCommand(
                EDb.Cassandra,
                $"SELECT id, username, password, full_name, email, phone_number, status FROM {KeyspaceName}.acc_srv_account WHERE id = ?;",
                [new NpOnDbCommandParam<ECassandraDbType>("id", targetId, ECassandraDbType.Uuid)]);

            var swQuery = Stopwatch.StartNew();
            var res = await driver.Execute(queryCmd);
            swQuery.Stop();

            Assert.True(res.Status);
            latencies.Add(swQuery.Elapsed.TotalMilliseconds);
        }

        swTotal.Stop();

        latencies.Sort();
        double p50 = latencies[(int)(iterations * 0.50)];
        double p95 = latencies[(int)(iterations * 0.95)];
        double p99 = latencies[(int)(iterations * 0.99)];
        double avg = latencies.Average();
        double opsPerSec = iterations / swTotal.Elapsed.TotalSeconds;

        output.WriteLine($"SCYLLADB POINT-LOOKUP BENCHMARK (1,000 queries): {swTotal.ElapsedMilliseconds} ms | {opsPerSec:F2} qps | avg={avg:F3}ms p50={p50:F3}ms p95={p95:F3}ms p99={p99:F3}ms");

        Assert.True(opsPerSec > 100, $"Throughput {opsPerSec} must exceed 100 op/s");

        await driver.DisconnectAsync();
    }
}
