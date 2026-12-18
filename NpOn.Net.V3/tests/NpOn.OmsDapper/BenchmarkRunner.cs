using System.Collections.Concurrent;
using System.Diagnostics;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Common.Infrastructures.DbFactories.NpOn.SqliteFactory;
using Dapper;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace NpOn.OmsDapper;

public sealed class BenchmarkDbContext(string connectionString) : DbContext
{
    public DbSet<AccountRModel> Accounts => Set<AccountRModel>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseNpgsql(connectionString);
        optionsBuilder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AccountRModel>(entity =>
        {
            entity.ToTable("acc_srv_account");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.UserName).HasColumnName("username");
            entity.Property(e => e.Password).HasColumnName("password");
            entity.Property(e => e.FullName).HasColumnName("full_name");
            entity.Property(e => e.PhoneNumber).HasColumnName("phone_number");
            entity.Property(e => e.AvatarUrl).HasColumnName("avatar_url");
            entity.Property(e => e.Permission).HasColumnName("permission");
            entity.Property(e => e.Email).HasColumnName("email");
            entity.Property(e => e.Status).HasColumnName("status");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            entity.Ignore(e => e.ProcessUId);
            entity.Ignore(e => e.TotalRow);
            entity.Ignore(e => e.Permissions);
            entity.Ignore(e => e.FieldMap);
        });
    }
}

public sealed class BenchmarkMetrics
{
    public string Name { get; set; } = string.Empty;
    public int Concurrency { get; set; }
    public int TotalQueries { get; set; }
    public int TotalRecords { get; set; }
    public double TotalDurationMs { get; set; }
    public double AvgLatencyMs { get; set; }
    public double MinLatencyMs { get; set; }
    public double MaxLatencyMs { get; set; }
    public double ThroughputRecordsPerSec { get; set; }
    public double ThroughputQueriesPerSec { get; set; }
    public int GcGen0 { get; set; }
    public int GcGen1 { get; set; }
    public int GcGen2 { get; set; }
    public double MemoryDeltaKb { get; set; }
    public double WorkingSetMb { get; set; }
}

public sealed class AggregatedBenchmarkMetrics
{
    public string Name { get; set; } = string.Empty;
    public int Concurrency { get; set; }
    public int TotalRuns { get; set; }
    public int TotalQueriesPerRun { get; set; }
    public int TotalRecordsPerRun { get; set; }

    public double MeanTotalDurationMs { get; set; }
    public double MeanAvgLatencyMs { get; set; }
    public double MinLatencyMs { get; set; }
    public double MaxLatencyMs { get; set; }
    public double P95LatencyMs { get; set; }

    public double MeanThroughputRecordsPerSec { get; set; }
    public double MeanThroughputQueriesPerSec { get; set; }

    public double MeanGcGen0 { get; set; }
    public double MeanGcGen1 { get; set; }
    public double MeanGcGen2 { get; set; }

    public double MeanMemoryDeltaKb { get; set; }
    public double MeanWorkingSetMb { get; set; }
}

public sealed class BenchmarkRunner
{
    private readonly string _connectionString;
    private readonly IPostgresFactoryWrapper _udalWrapper;
    private static readonly Lock ConsoleLock = new();

    static BenchmarkRunner()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public BenchmarkRunner(string connectionString, IPostgresFactoryWrapper udalWrapper)
    {
        _connectionString = connectionString;
        _udalWrapper = udalWrapper;
    }

    public void Log(string message, ConsoleColor color = ConsoleColor.White)
    {
        lock (ConsoleLock)
        {
            ConsoleColor originalColor = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.WriteLine(message);
            Console.ForegroundColor = originalColor;
        }
    }

    public static async Task<bool> CanConnectPostgresAsync(string connectionString)
    {
        try
        {
            var csb = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Timeout = 2,
                CommandTimeout = 2
            };
            await using var conn = new NpgsqlConnection(csb.ConnectionString);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await conn.OpenAsync(cts.Token).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SELECT 1 FROM acc_srv_account LIMIT 1", conn);
            await cmd.ExecuteScalarAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task WarmupAsync(int maxConcurrency = 100)
    {
        Log($"[WARMUP] Warming up JIT & pre-opening PostgreSQL connections ({maxConcurrency} concurrent)...", ConsoleColor.Cyan);

        var dTasks = new Task[maxConcurrency];
        for (int i = 0; i < maxConcurrency; i++)
        {
            dTasks[i] = Task.Run(async () =>
            {
                await using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();
                _ = (await conn.QueryAsync<AccountRModel>("SELECT * FROM acc_srv_account LIMIT 1")).ToList();
            });
        }
        await Task.WhenAll(dTasks);

        var efTasks = new Task[maxConcurrency];
        for (int i = 0; i < maxConcurrency; i++)
        {
            efTasks[i] = Task.Run(async () =>
            {
                await using var db = new BenchmarkDbContext(_connectionString);
                _ = await db.Accounts.AsNoTracking().Take(1).ToListAsync();
            });
        }
        await Task.WhenAll(efTasks);

        var uTasks = new Task[maxConcurrency];
        for (int i = 0; i < maxConcurrency; i++)
        {
            uTasks[i] = Task.Run(async () =>
            {
                _ = await _udalWrapper.QueryAsync<AccountRModel>(new NpOnDbCommand(EDb.Postgres, "SELECT * FROM acc_srv_account LIMIT 1"));
            });
        }
        await Task.WhenAll(uTasks);

        Log("[WARMUP] Completed successfully.\n", ConsoleColor.Green);
    }

    public async Task<BenchmarkMetrics> RunSingleSequentialAsync(string framework, int iterations)
    {
        ForceGc();
        int initialGen0 = GC.CollectionCount(0);
        int initialGen1 = GC.CollectionCount(1);
        int initialGen2 = GC.CollectionCount(2);
        long initialMemory = GC.GetTotalMemory(false);

        var latencies = new List<double>(iterations);
        int totalRecords = 0;
        var overallSw = Stopwatch.StartNew();

        for (int i = 0; i < iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            if (framework.Equals("Dapper", StringComparison.OrdinalIgnoreCase))
            {
                await using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();
                var list = (await conn.QueryAsync<AccountRModel>("SELECT * FROM acc_srv_account")).ToList();
                sw.Stop();
                latencies.Add(sw.Elapsed.TotalMilliseconds);
                totalRecords += list.Count;
            }
            else if (framework.Equals("EFCore", StringComparison.OrdinalIgnoreCase))
            {
                await using var db = new BenchmarkDbContext(_connectionString);
                var list = await db.Accounts.AsNoTracking().ToListAsync();
                sw.Stop();
                latencies.Add(sw.Elapsed.TotalMilliseconds);
                totalRecords += list.Count;
            }
            else
            {
                var list = await _udalWrapper.QueryAsync<AccountRModel>(new NpOnDbCommand(EDb.Postgres, "SELECT * FROM acc_srv_account"));
                sw.Stop();
                latencies.Add(sw.Elapsed.TotalMilliseconds);
                totalRecords += list.Count;
            }
        }

        overallSw.Stop();
        long finalMemory = GC.GetTotalMemory(false);

        return new BenchmarkMetrics
        {
            Name = framework,
            Concurrency = 1,
            TotalQueries = iterations,
            TotalRecords = totalRecords,
            TotalDurationMs = overallSw.Elapsed.TotalMilliseconds,
            AvgLatencyMs = latencies.Count > 0 ? latencies.Average() : 0,
            MinLatencyMs = latencies.Count > 0 ? latencies.Min() : 0,
            MaxLatencyMs = latencies.Count > 0 ? latencies.Max() : 0,
            ThroughputRecordsPerSec = Math.Round(totalRecords / Math.Max(0.0001, overallSw.Elapsed.TotalSeconds), 2),
            ThroughputQueriesPerSec = Math.Round(iterations / Math.Max(0.0001, overallSw.Elapsed.TotalSeconds), 2),
            GcGen0 = GC.CollectionCount(0) - initialGen0,
            GcGen1 = GC.CollectionCount(1) - initialGen1,
            GcGen2 = GC.CollectionCount(2) - initialGen2,
            MemoryDeltaKb = Math.Round((finalMemory - initialMemory) / 1024.0, 2),
            WorkingSetMb = Math.Round(Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), 2)
        };
    }

    public async Task<BenchmarkMetrics> RunConcurrentBenchmarkAsync(string framework, int concurrency)
    {
        ForceGc();
        int initialGen0 = GC.CollectionCount(0);
        int initialGen1 = GC.CollectionCount(1);
        int initialGen2 = GC.CollectionCount(2);
        long initialMemory = GC.GetTotalMemory(false);

        var latencies = new double[concurrency];
        var recordsCount = new int[concurrency];
        var overallSw = Stopwatch.StartNew();

        var tasks = new Task[concurrency];
        for (int i = 0; i < concurrency; i++)
        {
            int idx = i;
            tasks[idx] = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                if (framework.Equals("Dapper", StringComparison.OrdinalIgnoreCase))
                {
                    await using var conn = new NpgsqlConnection(_connectionString);
                    await conn.OpenAsync();
                    var list = (await conn.QueryAsync<AccountRModel>("SELECT * FROM acc_srv_account")).ToList();
                    sw.Stop();
                    latencies[idx] = sw.Elapsed.TotalMilliseconds;
                    recordsCount[idx] = list.Count;
                }
                else if (framework.Equals("EFCore", StringComparison.OrdinalIgnoreCase))
                {
                    await using var db = new BenchmarkDbContext(_connectionString);
                    var list = await db.Accounts.AsNoTracking().ToListAsync();
                    sw.Stop();
                    latencies[idx] = sw.Elapsed.TotalMilliseconds;
                    recordsCount[idx] = list.Count;
                }
                else
                {
                    var list = await _udalWrapper.QueryAsync<AccountRModel>(new NpOnDbCommand(EDb.Postgres, "SELECT * FROM acc_srv_account"));
                    sw.Stop();
                    latencies[idx] = sw.Elapsed.TotalMilliseconds;
                    recordsCount[idx] = list.Count;
                }
            });
        }

        await Task.WhenAll(tasks);
        overallSw.Stop();
        long finalMemory = GC.GetTotalMemory(false);

        int totalRecords = recordsCount.Sum();
        return new BenchmarkMetrics
        {
            Name = framework,
            Concurrency = concurrency,
            TotalQueries = concurrency,
            TotalRecords = totalRecords,
            TotalDurationMs = overallSw.Elapsed.TotalMilliseconds,
            AvgLatencyMs = latencies.Length > 0 ? latencies.Average() : 0,
            MinLatencyMs = latencies.Length > 0 ? latencies.Min() : 0,
            MaxLatencyMs = latencies.Length > 0 ? latencies.Max() : 0,
            ThroughputRecordsPerSec = Math.Round(totalRecords / Math.Max(0.0001, overallSw.Elapsed.TotalSeconds), 2),
            ThroughputQueriesPerSec = Math.Round(concurrency / Math.Max(0.0001, overallSw.Elapsed.TotalSeconds), 2),
            GcGen0 = GC.CollectionCount(0) - initialGen0,
            GcGen1 = GC.CollectionCount(1) - initialGen1,
            GcGen2 = GC.CollectionCount(2) - initialGen2,
            MemoryDeltaKb = Math.Round((finalMemory - initialMemory) / 1024.0, 2),
            WorkingSetMb = Math.Round(Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), 2)
        };
    }

    public async Task<(AggregatedBenchmarkMetrics Dapper, AggregatedBenchmarkMetrics EfCore, AggregatedBenchmarkMetrics Udal)> RunTriadSequentialBenchmarkAsync(
        int iterationsPerRun,
        int totalRuns,
        Action<int, int, BenchmarkMetrics, BenchmarkMetrics, BenchmarkMetrics>? onProgress = null)
    {
        var dapperTrials = new List<BenchmarkMetrics>(totalRuns);
        var efCoreTrials = new List<BenchmarkMetrics>(totalRuns);
        var udalTrials = new List<BenchmarkMetrics>(totalRuns);

        for (int run = 1; run <= totalRuns; run++)
        {
            BenchmarkMetrics dapperM;
            BenchmarkMetrics efCoreM;
            BenchmarkMetrics udalM;

            int mode = run % 3;
            if (mode == 1)
            {
                dapperM = await RunSingleSequentialAsync("Dapper", iterationsPerRun);
                efCoreM = await RunSingleSequentialAsync("EFCore", iterationsPerRun);
                udalM = await RunSingleSequentialAsync("UDAL", iterationsPerRun);
            }
            else if (mode == 2)
            {
                efCoreM = await RunSingleSequentialAsync("EFCore", iterationsPerRun);
                udalM = await RunSingleSequentialAsync("UDAL", iterationsPerRun);
                dapperM = await RunSingleSequentialAsync("Dapper", iterationsPerRun);
            }
            else
            {
                udalM = await RunSingleSequentialAsync("UDAL", iterationsPerRun);
                dapperM = await RunSingleSequentialAsync("Dapper", iterationsPerRun);
                efCoreM = await RunSingleSequentialAsync("EFCore", iterationsPerRun);
            }

            dapperTrials.Add(dapperM);
            efCoreTrials.Add(efCoreM);
            udalTrials.Add(udalM);

            onProgress?.Invoke(run, totalRuns, dapperM, efCoreM, udalM);
        }

        return (
            Aggregate("Dapper", 1, totalRuns, dapperTrials),
            Aggregate("EFCore", 1, totalRuns, efCoreTrials),
            Aggregate("UDAL", 1, totalRuns, udalTrials)
        );
    }

    public async Task<(AggregatedBenchmarkMetrics Dapper, AggregatedBenchmarkMetrics EfCore, AggregatedBenchmarkMetrics Udal)> RunTriadConcurrentBenchmarkAsync(
        int concurrency,
        int totalRuns,
        Action<int, int, BenchmarkMetrics, BenchmarkMetrics, BenchmarkMetrics>? onProgress = null)
    {
        var dapperTrials = new List<BenchmarkMetrics>(totalRuns);
        var efCoreTrials = new List<BenchmarkMetrics>(totalRuns);
        var udalTrials = new List<BenchmarkMetrics>(totalRuns);

        for (int run = 1; run <= totalRuns; run++)
        {
            BenchmarkMetrics dapperM;
            BenchmarkMetrics efCoreM;
            BenchmarkMetrics udalM;

            int mode = run % 3;
            if (mode == 1)
            {
                dapperM = await RunConcurrentBenchmarkAsync("Dapper", concurrency);
                efCoreM = await RunConcurrentBenchmarkAsync("EFCore", concurrency);
                udalM = await RunConcurrentBenchmarkAsync("UDAL", concurrency);
            }
            else if (mode == 2)
            {
                efCoreM = await RunConcurrentBenchmarkAsync("EFCore", concurrency);
                udalM = await RunConcurrentBenchmarkAsync("UDAL", concurrency);
                dapperM = await RunConcurrentBenchmarkAsync("Dapper", concurrency);
            }
            else
            {
                udalM = await RunConcurrentBenchmarkAsync("UDAL", concurrency);
                dapperM = await RunConcurrentBenchmarkAsync("Dapper", concurrency);
                efCoreM = await RunConcurrentBenchmarkAsync("EFCore", concurrency);
            }

            dapperTrials.Add(dapperM);
            efCoreTrials.Add(efCoreM);
            udalTrials.Add(udalM);

            onProgress?.Invoke(run, totalRuns, dapperM, efCoreM, udalM);
        }

        return (
            Aggregate("Dapper", concurrency, totalRuns, dapperTrials),
            Aggregate("EFCore", concurrency, totalRuns, efCoreTrials),
            Aggregate("UDAL", concurrency, totalRuns, udalTrials)
        );
    }

    public static async Task<(BenchmarkMetrics DapperSqlite, BenchmarkMetrics UdalSqlite, BenchmarkMetrics UdalIlEmitHotPath)> RunOfflineSqliteFallbackAsync(int runs = 5)
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"npon_v3_omsdapper_offline_{Guid.CreateVersion7():N}.db");
        string sqliteConnStr = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared;";

        try
        {
            await using (var initConn = new SqliteConnection(sqliteConnStr))
            {
                await initConn.OpenAsync();
                await initConn.ExecuteAsync("""
                    CREATE TABLE IF NOT EXISTS acc_srv_account (
                        id TEXT PRIMARY KEY,
                        username TEXT NOT NULL,
                        password TEXT NOT NULL,
                        full_name TEXT NULL,
                        phone_number TEXT NULL,
                        avatar_url TEXT NULL,
                        permission INTEGER NOT NULL,
                        email TEXT NULL,
                        status INTEGER NOT NULL
                    );
                    """);

                var seedRows = Enumerable.Range(1, 500).Select(i => new
                {
                    id = Guid.CreateVersion7().ToString("D"),
                    username = $"bench_user_{i}",
                    password = "v2$PBKDF2-SHA256$600000$salt$hash",
                    full_name = $"Bench User {i}",
                    phone_number = $"090000{i:D4}",
                    avatar_url = $"https://cdn.npon.local/a/{i}.png",
                    permission = 3,
                    email = $"user{i}@npon.local",
                    status = 1
                }).ToList();

                await initConn.ExecuteAsync(
                    "INSERT INTO acc_srv_account (id, username, password, full_name, phone_number, avatar_url, permission, email, status) " +
                    "VALUES (@id, @username, @password, @full_name, @phone_number, @avatar_url, @permission, @email, @status);",
                    seedRows);
            }

            await using var udalSqlite = new SqliteFactoryWrapper(sqliteConnStr, isUseCaching: false);

            // Ensure Dapper can parse SQLite TEXT UUIDs into Guid (UDAL handles string -> Guid natively via NpOnTypeConverter)
            SqlMapper.AddTypeHandler(new SqliteGuidTypeHandler());

            // Warmup JIT & SQLite read caches
            await using (var warmConn = new SqliteConnection(sqliteConnStr))
            {
                await warmConn.OpenAsync();
                _ = (await warmConn.QueryAsync<AccountRModel>("SELECT id, username, password, full_name, phone_number, avatar_url, permission, email, status FROM acc_srv_account LIMIT 1")).ToList();
            }
            _ = await udalSqlite.QueryAsync<AccountRModel>(new NpOnDbCommand(EDb.Sqlite, "SELECT id, username, password, full_name, phone_number, avatar_url, permission, email, status FROM acc_srv_account LIMIT 1"));

            // 1. Isolated per-framework rotated Dapper vs UDAL over SQLite (separate GC & memory attribution)
            const string sqliteQuery = "SELECT id, username, password, full_name, phone_number, avatar_url, permission, email, status FROM acc_srv_account";
            int dapperRecords = 0, udalRecords = 0;
            double dapperTotalMs = 0, udalTotalMs = 0;
            int dapperGen0 = 0, dapperGen1 = 0, dapperGen2 = 0;
            int udalGen0 = 0, udalGen1 = 0, udalGen2 = 0;
            long dapperMemDeltaBytes = 0, udalMemDeltaBytes = 0;

            async Task RunDapperTrialAsync()
            {
                ForceGc();
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                long memStart = GC.GetTotalMemory(false);
                var sw = Stopwatch.StartNew();
                await using var conn = new SqliteConnection(sqliteConnStr);
                await conn.OpenAsync();
                var list = (await conn.QueryAsync<AccountRModel>(sqliteQuery)).ToList();
                sw.Stop();
                long memEnd = GC.GetTotalMemory(false);
                dapperTotalMs += sw.Elapsed.TotalMilliseconds;
                dapperRecords += list.Count;
                dapperGen0 += GC.CollectionCount(0) - g0;
                dapperGen1 += GC.CollectionCount(1) - g1;
                dapperGen2 += GC.CollectionCount(2) - g2;
                dapperMemDeltaBytes += memEnd - memStart;
            }

            async Task RunUdalTrialAsync()
            {
                ForceGc();
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                long memStart = GC.GetTotalMemory(false);
                var sw = Stopwatch.StartNew();
                var uList = await udalSqlite.QueryAsync<AccountRModel>(new NpOnDbCommand(EDb.Sqlite, sqliteQuery));
                sw.Stop();
                long memEnd = GC.GetTotalMemory(false);
                udalTotalMs += sw.Elapsed.TotalMilliseconds;
                udalRecords += uList.Count;
                udalGen0 += GC.CollectionCount(0) - g0;
                udalGen1 += GC.CollectionCount(1) - g1;
                udalGen2 += GC.CollectionCount(2) - g2;
                udalMemDeltaBytes += memEnd - memStart;
            }

            for (int r = 1; r <= runs; r++)
            {
                if (r % 2 == 1)
                {
                    await RunDapperTrialAsync();
                    await RunUdalTrialAsync();
                }
                else
                {
                    await RunUdalTrialAsync();
                    await RunDapperTrialAsync();
                }
            }

            // 2. Dynamic IL Emit Hot-Path 10,000-iteration Zero GC Gen2 verification
            string[] cols = ["id", "username", "password", "full_name", "phone_number", "email"];
            var mapper = Common.Extensions.NpOn.ICommonDb.DbResults.DynamicObjectMapper.GetOrCreateRowMapper<AccountRModel>(cols);
            object?[] buffer = System.Buffers.ArrayPool<object?>.Shared.Rent(cols.Length);
            buffer[0] = Guid.CreateVersion7();
            buffer[1] = "il_bench_user";
            buffer[2] = "hash";
            buffer[3] = "IL Emit User";
            buffer[4] = "0901234567";
            buffer[5] = "bench@npon.local";
            using var result = new Common.Extensions.NpOn.ICommonDb.DbResults.NpOnWrapperResult(cols, 1, buffer);

            for (int i = 0; i < 200; i++)
            {
                _ = mapper(result, 0);
            }

            ForceGc();
            int ilG0 = GC.CollectionCount(0), ilG1 = GC.CollectionCount(1), ilG2 = GC.CollectionCount(2);
            long ilMemStart = GC.GetTotalMemory(false);

            const int ilIterations = 10_000;
            var ilSw = Stopwatch.StartNew();
            for (int i = 0; i < ilIterations; i++)
            {
                _ = mapper(result, 0);
            }
            ilSw.Stop();

            long ilMemEnd = GC.GetTotalMemory(false);
            int ilGen2Delta = GC.CollectionCount(2) - ilG2;
            if (ilGen2Delta != 0)
            {
                throw new InvalidOperationException($"Dynamic IL Emit hot-path triggered GC Gen2 collections ({ilGen2Delta} != 0).");
            }

            double workingSetMb = Math.Round(Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), 2);
            var dapperMetric = new BenchmarkMetrics
            {
                Name = "Dapper (SQLite Fallback)",
                Concurrency = 1,
                TotalQueries = runs,
                TotalRecords = dapperRecords,
                TotalDurationMs = Math.Round(dapperTotalMs, 2),
                AvgLatencyMs = Math.Round(dapperTotalMs / runs, 2),
                ThroughputRecordsPerSec = Math.Round(dapperRecords / Math.Max(0.0001, dapperTotalMs / 1000.0), 0),
                GcGen0 = dapperGen0,
                GcGen1 = dapperGen1,
                GcGen2 = dapperGen2,
                MemoryDeltaKb = Math.Round(dapperMemDeltaBytes / (1024.0 * runs), 2),
                WorkingSetMb = workingSetMb
            };

            var udalSqliteMetric = new BenchmarkMetrics
            {
                Name = "UDAL (SQLite IL-Emit)",
                Concurrency = 1,
                TotalQueries = runs,
                TotalRecords = udalRecords,
                TotalDurationMs = Math.Round(udalTotalMs, 2),
                AvgLatencyMs = Math.Round(udalTotalMs / runs, 2),
                ThroughputRecordsPerSec = Math.Round(udalRecords / Math.Max(0.0001, udalTotalMs / 1000.0), 0),
                GcGen0 = udalGen0,
                GcGen1 = udalGen1,
                GcGen2 = udalGen2,
                MemoryDeltaKb = Math.Round(udalMemDeltaBytes / (1024.0 * runs), 2),
                WorkingSetMb = workingSetMb
            };

            var ilEmitMetric = new BenchmarkMetrics
            {
                Name = "UDAL (Dynamic IL Hot-Path 10k)",
                Concurrency = 1,
                TotalQueries = ilIterations,
                TotalRecords = ilIterations,
                TotalDurationMs = Math.Round(ilSw.Elapsed.TotalMilliseconds, 2),
                AvgLatencyMs = Math.Round(ilSw.Elapsed.TotalMilliseconds / ilIterations, 5),
                ThroughputRecordsPerSec = Math.Round(ilIterations / Math.Max(0.0001, ilSw.Elapsed.TotalSeconds), 0),
                GcGen0 = GC.CollectionCount(0) - ilG0,
                GcGen1 = GC.CollectionCount(1) - ilG1,
                GcGen2 = ilGen2Delta,
                MemoryDeltaKb = Math.Round((ilMemEnd - ilMemStart) / 1024.0, 2),
                WorkingSetMb = workingSetMb
            };

            return (dapperMetric, udalSqliteMetric, ilEmitMetric);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                try { File.Delete(dbPath); } catch { }
            }
        }
    }

    private static AggregatedBenchmarkMetrics Aggregate(string name, int concurrency, int totalRuns, List<BenchmarkMetrics> trials)
    {
        var allAvgLatencies = trials.Select(t => t.AvgLatencyMs).OrderBy(x => x).ToList();
        int p95Index = Math.Min(allAvgLatencies.Count - 1, (int)Math.Floor(allAvgLatencies.Count * 0.95));

        return new AggregatedBenchmarkMetrics
        {
            Name = name,
            Concurrency = concurrency,
            TotalRuns = totalRuns,
            TotalQueriesPerRun = trials[0].TotalQueries,
            TotalRecordsPerRun = trials[0].TotalRecords,
            MeanTotalDurationMs = Math.Round(trials.Average(t => t.TotalDurationMs), 2),
            MeanAvgLatencyMs = Math.Round(trials.Average(t => t.AvgLatencyMs), 2),
            MinLatencyMs = Math.Round(trials.Min(t => t.MinLatencyMs), 2),
            MaxLatencyMs = Math.Round(trials.Max(t => t.MaxLatencyMs), 2),
            P95LatencyMs = Math.Round(allAvgLatencies[p95Index], 2),
            MeanThroughputRecordsPerSec = Math.Round(trials.Average(t => t.ThroughputRecordsPerSec), 0),
            MeanThroughputQueriesPerSec = Math.Round(trials.Average(t => t.ThroughputQueriesPerSec), 1),
            MeanGcGen0 = Math.Round(trials.Average(t => t.GcGen0), 1),
            MeanGcGen1 = Math.Round(trials.Average(t => t.GcGen1), 1),
            MeanGcGen2 = Math.Round(trials.Average(t => t.GcGen2), 1),
            MeanMemoryDeltaKb = Math.Round(trials.Average(t => t.MemoryDeltaKb), 0),
            MeanWorkingSetMb = Math.Round(trials.Average(t => t.WorkingSetMb), 1)
        };
    }

    private sealed class SqliteGuidTypeHandler : SqlMapper.TypeHandler<Guid>
    {
        public override void SetValue(System.Data.IDbDataParameter parameter, Guid value) => parameter.Value = value.ToString("D");

        public override Guid Parse(object value) => value switch
        {
            Guid g => g,
            string s => Guid.Parse(s),
            byte[] b => new Guid(b),
            _ => Guid.Parse(value.ToString()!)
        };
    }

    private static void ForceGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
