using System.Text;
using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Common.Infrastructures.NpOn.PostgresExtCm.Results;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace NpOn.OmsDapper;

internal static class Program
{
    private static string GetConnectionString()
    {
        string? envConn = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
        return !string.IsNullOrWhiteSpace(envConn)
            ? envConn
            : "Host=127.0.0.1;Port=5432;Username=postgres;Password=password;Database=account;Pooling=true;Maximum Pool Size=300;";
    }

    private static async Task Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        ThreadPool.SetMinThreads(300, 300);

        bool forceOffline = args.Any(a => a.Equals("--smoke", StringComparison.OrdinalIgnoreCase)
                                       || a.Equals("--offline", StringComparison.OrdinalIgnoreCase));
        bool forceLive = args.Any(a => a.Equals("--live", StringComparison.OrdinalIgnoreCase));

        int totalRuns = 100;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--runs", StringComparison.OrdinalIgnoreCase) &&
                i + 1 < args.Length &&
                int.TryParse(args[i + 1], out int parsedRuns) &&
                parsedRuns > 0)
            {
                totalRuns = parsedRuns;
            }
        }

        string connStr = GetConnectionString();
        bool canConnectPg = !forceOffline && await BenchmarkRunner.CanConnectPostgresAsync(connStr);

        if (forceLive && !canConnectPg)
        {
            throw new InvalidOperationException("Live Postgres mode requested (--live), but acc_srv_account on Postgres is unreachable.");
        }

        long dapperSize = new FileInfo(typeof(SqlMapper).Assembly.Location).Length;
        long efCoreSize = new FileInfo(typeof(DbContext).Assembly.Location).Length;
        long udalSize = new FileInfo(typeof(PostgresResultSetWrapper).Assembly.Location).Length;

        if (!canConnectPg)
        {
            Console.WriteLine("================================================================================");
            Console.WriteLine("  NPON.NET V3 BENCHMARK: OFFLINE SQLITE + DYNAMIC IL-EMIT FALLBACK MODE");
            Console.WriteLine("  (PostgreSQL unreachable on localhost; pass --live when Postgres is running)");
            Console.WriteLine("================================================================================");

            var (dapperM, udalSqliteM, ilHotM) = await BenchmarkRunner.RunOfflineSqliteFallbackAsync(totalRuns);

            Console.WriteLine($"[DAPPER SQLite ] Avg={dapperM.AvgLatencyMs:F2}ms | {dapperM.ThroughputRecordsPerSec:N0} rec/s | Gen0/1/2={dapperM.GcGen0}/{dapperM.GcGen1}/{dapperM.GcGen2} | MemDelta={dapperM.MemoryDeltaKb:F1} KB | WS={dapperM.WorkingSetMb:F1} MB");
            Console.WriteLine($"[UDAL   SQLite ] Avg={udalSqliteM.AvgLatencyMs:F2}ms | {udalSqliteM.ThroughputRecordsPerSec:N0} rec/s | Gen0/1/2={udalSqliteM.GcGen0}/{udalSqliteM.GcGen1}/{udalSqliteM.GcGen2} | MemDelta={udalSqliteM.MemoryDeltaKb:F1} KB | WS={udalSqliteM.WorkingSetMb:F1} MB");
            Console.WriteLine($"[UDAL   IL-Emit] {ilHotM.TotalQueries:N0} iters in {ilHotM.TotalDurationMs:F2}ms | {ilHotM.ThroughputRecordsPerSec:N0} ops/s | Gen0/1/2={ilHotM.GcGen0}/{ilHotM.GcGen1}/{ilHotM.GcGen2} | MemDelta={ilHotM.MemoryDeltaKb:F1} KB | WS={ilHotM.WorkingSetMb:F1} MB");
            Console.WriteLine($"[FOOTPRINT     ] Dapper={dapperSize / 1024.0:F1} KB | EF Core={efCoreSize / 1024.0:F1} KB | UDAL (NpOn.Data.Postgres)={udalSize / 1024.0:F1} KB");
            return;
        }

        var connBuilder = new NpgsqlConnectionStringBuilder(connStr);
        int requestedPoolSize = Math.Clamp(connBuilder.MaxPoolSize, 1, 300);
        int serverMaxConnections = await QueryServerMaxConnectionsAsync(connStr);
        // Reserve headroom for superuser/existing sessions and split evenly between the Dapper/EFCore pool and UDAL pool.
        int maxPoolSize = Math.Min(requestedPoolSize, Math.Max(10, (serverMaxConnections - 16) / 2));

        connBuilder.MaxPoolSize = maxPoolSize;
        string fairConnStr = connBuilder.ConnectionString;

        Console.WriteLine("================================================================================");
        Console.WriteLine($"  NPON.NET V3 3-WAY BENCHMARK: UNIFIED UDAL vs DAPPER vs EF CORE ({totalRuns} RUNS)");
        Console.WriteLine("================================================================================");
        Console.WriteLine($"Connection: Host={connBuilder.Host};Port={connBuilder.Port};Database={connBuilder.Database};ServerMaxConn={serverMaxConnections};FairPoolPerSide={maxPoolSize}");

        var poolStore = new ObjectPoolStore();
        poolStore.PreAllocate(() => new PostgresResultSetWrapper(), maxPoolSize);

        var udalConnBuilder = new NpgsqlConnectionStringBuilder(fairConnStr)
        {
            ApplicationName = "OmsDapper_V3_UDAL",
            MaxPoolSize = maxPoolSize
        };

        await using var udalWrapper = new PostgresFactoryWrapper(
            udalConnBuilder.ConnectionString,
            poolStore,
            connectionNumber: maxPoolSize,
            isUseCaching: true);

        var runner = new BenchmarkRunner(fairConnStr, udalWrapper);
        await runner.WarmupAsync(Math.Min(100, maxPoolSize));

        var dapperAggregated = new List<AggregatedBenchmarkMetrics>();
        var efCoreAggregated = new List<AggregatedBenchmarkMetrics>();
        var udalAggregated = new List<AggregatedBenchmarkMetrics>();

        var (seqDapper, seqEfCore, seqUdal) = await runner.RunTriadSequentialBenchmarkAsync(10, totalRuns);
        dapperAggregated.Add(seqDapper);
        efCoreAggregated.Add(seqEfCore);
        udalAggregated.Add(seqUdal);
        PrintTriadSummary("Seq", seqDapper, seqEfCore, seqUdal, runner);

        foreach (int c in new[] { 5, 10, 25, 50, 100 })
        {
            var (cDapper, cEfCore, cUdal) = await runner.RunTriadConcurrentBenchmarkAsync(c, totalRuns);
            dapperAggregated.Add(cDapper);
            efCoreAggregated.Add(cEfCore);
            udalAggregated.Add(cUdal);
            PrintTriadSummary($"c={c:D3}", cDapper, cEfCore, cUdal, runner);
        }

        string reportsDir = Path.Combine(Path.GetTempPath(), "npon_v3_benchmarks");
        Directory.CreateDirectory(reportsDir);
        string reportPath = Path.Combine(reportsDir, $"benchmark_3way_{DateTime.UtcNow:yyyyMMdd_HHmmss}.md");
        File.WriteAllText(reportPath, GenerateMarkdownReport(dapperAggregated, efCoreAggregated, udalAggregated, dapperSize, efCoreSize, udalSize, totalRuns));
        runner.Log($"\n[SUCCESS] 3-Way Benchmark report written to: {reportPath}", ConsoleColor.Yellow);
    }

    private static async Task<int> QueryServerMaxConnectionsAsync(string connectionString)
    {
        try
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SHOW max_connections;", conn);
            object? scalar = await cmd.ExecuteScalarAsync();
            if (scalar is not null && int.TryParse(scalar.ToString(), out int parsed) && parsed > 0)
            {
                return parsed;
            }
        }
        catch
        {
            // Fall back to PostgreSQL default max_connections.
        }

        return 100;
    }

    private static void PrintTriadSummary(
        string label,
        AggregatedBenchmarkMetrics d,
        AggregatedBenchmarkMetrics e,
        AggregatedBenchmarkMetrics u,
        BenchmarkRunner runner)
    {
        runner.Log($"[DAPPER {label}] Mean={d.MeanAvgLatencyMs:F2}ms P95={d.P95LatencyMs:F2}ms | {d.MeanThroughputRecordsPerSec:N0} rec/s | Gen0/1/2={d.MeanGcGen0:F1}/{d.MeanGcGen1:F1}/{d.MeanGcGen2:F1} | MemDelta={d.MeanMemoryDeltaKb:F0} KB | WS={d.MeanWorkingSetMb:F1} MB", ConsoleColor.Cyan);
        runner.Log($"[EFCORE {label}] Mean={e.MeanAvgLatencyMs:F2}ms P95={e.P95LatencyMs:F2}ms | {e.MeanThroughputRecordsPerSec:N0} rec/s | Gen0/1/2={e.MeanGcGen0:F1}/{e.MeanGcGen1:F1}/{e.MeanGcGen2:F1} | MemDelta={e.MeanMemoryDeltaKb:F0} KB | WS={e.MeanWorkingSetMb:F1} MB", ConsoleColor.Magenta);
        runner.Log($"[UDAL   {label}] Mean={u.MeanAvgLatencyMs:F2}ms P95={u.P95LatencyMs:F2}ms | {u.MeanThroughputRecordsPerSec:N0} rec/s | Gen0/1/2={u.MeanGcGen0:F1}/{u.MeanGcGen1:F1}/{u.MeanGcGen2:F1} | MemDelta={u.MeanMemoryDeltaKb:F0} KB | WS={u.MeanWorkingSetMb:F1} MB", ConsoleColor.Green);
    }

    public static string GenerateMarkdownReport(
        List<AggregatedBenchmarkMetrics> dapper,
        List<AggregatedBenchmarkMetrics> efCore,
        List<AggregatedBenchmarkMetrics> udal,
        long dapperSize,
        long efCoreSize,
        long udalSize,
        int totalRuns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# NpOn.Net V3: 3-Way Rotated Execution Benchmark (Unified UDAL vs Dapper vs EF Core 9)");
        sb.AppendLine($"- **Timestamp (UTC)**: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- **Rotated Trials**: {totalRuns} runs per level");
        sb.AppendLine($"- **DLL Footprint**: Dapper={dapperSize / 1024.0:F1} KB | EF Core={efCoreSize / 1024.0:F1} KB | UDAL={udalSize / 1024.0:F1} KB");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Framework | Mean Latency (ms) | P95 (ms) | Throughput (rec/s) | GC Gen0/1/2 | Mem Delta (KB) | WS (MB) |");
        sb.AppendLine("|:---|:---|:---:|:---:|:---:|:---:|:---:|:---:|");
        for (int i = 0; i < dapper.Count; i++)
        {
            var d = dapper[i];
            var e = efCore[i];
            var u = udal[i];
            string scenario = d.Concurrency == 1 ? "Sequential (10x)" : $"Concurrent ({d.Concurrency} tasks)";
            sb.AppendLine($"| {scenario} | Dapper 2.1 | {d.MeanAvgLatencyMs:F2} | {d.P95LatencyMs:F2} | {d.MeanThroughputRecordsPerSec:N0} | {d.MeanGcGen0:F1}/{d.MeanGcGen1:F1}/{d.MeanGcGen2:F1} | {d.MeanMemoryDeltaKb:F0} | {d.MeanWorkingSetMb:F1} |");
            sb.AppendLine($"| {scenario} | EF Core 9.0 | {e.MeanAvgLatencyMs:F2} | {e.P95LatencyMs:F2} | {e.MeanThroughputRecordsPerSec:N0} | {e.MeanGcGen0:F1}/{e.MeanGcGen1:F1}/{e.MeanGcGen2:F1} | {e.MeanMemoryDeltaKb:F0} | {e.MeanWorkingSetMb:F1} |");
            sb.AppendLine($"| {scenario} | Unified UDAL | {u.MeanAvgLatencyMs:F2} | {u.P95LatencyMs:F2} | {u.MeanThroughputRecordsPerSec:N0} | {u.MeanGcGen0:F1}/{u.MeanGcGen1:F1}/{u.MeanGcGen2:F1} | {u.MeanMemoryDeltaKb:F0} | {u.MeanWorkingSetMb:F1} |");
        }
        return sb.ToString();
    }
}
