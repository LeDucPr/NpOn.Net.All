using System.Collections.Concurrent;
using System.Reflection;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.Connections;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.DbFactories.NpOn.RedisFactory;
using Common.Infrastructures.NpOn.RedisExtCm.Commands;
using Common.Infrastructures.NpOn.RedisExtCm.Connections;
using Common.Infrastructures.NpOn.RedisExtCm.Results;
using StackExchange.Redis;

namespace NpOn.Core.Tests;

public class RedisAtomicPrimitivesTests
{
    [Fact]
    public void RedisDbCommand_FactoryMethods_ShouldSetExpectedPropertiesAndAccessModes()
    {
        var nxCmd = RedisDbCommand.CreateSetIfNotExists("catalog:ver", "1700000000000");
        Assert.Equal(ERedisCommand.Set, nxCmd.CommandTypeTypeType);
        Assert.Equal("catalog:ver", nxCmd.Key);
        Assert.Equal("1700000000000", nxCmd.Value.ToString());
        Assert.Equal(When.NotExists, nxCmd.WhenCondition);
        Assert.Null(nxCmd.Expiry);
        Assert.Equal(EDbAccessMode.Write, nxCmd.AccessMode);

        var incrCmd = RedisDbCommand.CreateStringIncrement("acc:ver", 3, TimeSpan.FromMinutes(10));
        Assert.Equal(ERedisCommand.StringIncrement, incrCmd.CommandTypeTypeType);
        Assert.Equal(3L, incrCmd.IncrementBy);
        Assert.Equal(TimeSpan.FromMinutes(10), incrCmd.Expiry);
        Assert.Equal(EDbAccessMode.Write, incrCmd.AccessMode);

        var hgetCmd = RedisDbCommand.CreateHashGet("acc:overrides", "user-1");
        Assert.Equal(ERedisCommand.HashGet, hgetCmd.CommandTypeTypeType);
        Assert.Equal("user-1", hgetCmd.Value.ToString());
        Assert.True(hgetCmd.IsReadCommand);
        Assert.Equal(EDbAccessMode.Read, hgetCmd.AccessMode);

        var hdelCmd = RedisDbCommand.CreateHashDelete("acc:overrides", ["u1", "u2"]);
        Assert.Equal(ERedisCommand.HashDelete, hdelCmd.CommandTypeTypeType);
        Assert.Equal(2, hdelCmd.Values!.Length);
        Assert.Equal(EDbAccessMode.Write, hdelCmd.AccessMode);

        var zaddCmd = RedisDbCommand.CreateSortedSetAdd("revoked:zset", "sid-1", 1765000000d, TimeSpan.FromHours(1));
        Assert.Equal(ERedisCommand.SortedSetAdd, zaddCmd.CommandTypeTypeType);
        Assert.Equal("sid-1", zaddCmd.Value.ToString());
        Assert.Equal(1765000000d, zaddCmd.Score);
        Assert.Equal(TimeSpan.FromHours(1), zaddCmd.Expiry);

        var zremCmd = RedisDbCommand.CreateSortedSetRemove("revoked:zset", ["sid-1", "sid-2"]);
        Assert.Equal(ERedisCommand.SortedSetRemove, zremCmd.CommandTypeTypeType);
        Assert.Equal(2, zremCmd.Values!.Length);

        var zrangeCmd = RedisDbCommand.CreateSortedSetRangeByScore(
            "revoked:zset",
            minScore: 100d,
            maxScore: 500d,
            exclude: Exclude.Start,
            order: Order.Descending,
            skip: 1,
            take: 25);
        Assert.Equal(ERedisCommand.SortedSetRangeByScore, zrangeCmd.CommandTypeTypeType);
        Assert.Equal(100d, zrangeCmd.MinScore);
        Assert.Equal(500d, zrangeCmd.MaxScore);
        Assert.Equal(Exclude.Start, zrangeCmd.ScoreExclude);
        Assert.Equal(Order.Descending, zrangeCmd.SortOrder);
        Assert.Equal(1L, zrangeCmd.Skip);
        Assert.Equal(25L, zrangeCmd.Take);
        Assert.True(zrangeCmd.IsReadCommand);
        Assert.Equal(EDbAccessMode.Read, zrangeCmd.AccessMode);

        var zremRangeCmd = RedisDbCommand.CreateSortedSetRemoveRangeByScore("revoked:zset", double.NegativeInfinity, 99d);
        Assert.Equal(ERedisCommand.SortedSetRemoveRangeByScore, zremRangeCmd.CommandTypeTypeType);
        Assert.Equal(double.NegativeInfinity, zremRangeCmd.MinScore);
        Assert.Equal(99d, zremRangeCmd.MaxScore);
    }

    [Fact]
    public void RedisDbCommand_FromExecuteCommand_ShouldParseNewJsonDescriptors()
    {
        var batchExec = new NpOnDbExecuteCommand
        {
            ExecType = EExecType.Query,
            CommandText = """
            {
              "ops": [
                { "op": "setnx", "key": "cat:ver", "value": "100" },
                { "op": "incrby", "key": "cat:seq", "by": 5 },
                { "op": "hget", "key": "acc:hash", "field": "@accountId" },
                { "op": "hdel", "key": "acc:hash", "fields": ["f1", "f2"] },
                { "op": "zadd", "key": "rev:z", "member": "sid-1", "score": 1234.5 },
                { "op": "zrem", "key": "rev:z", "members": ["sid-2", "sid-3"] },
                { "op": "zremrangebyscore", "key": "rev:z", "minScore": 0, "maxScore": 1000 },
                { "op": "zrangebyscore", "key": "rev:z", "minScore": 1000, "maxScore": 9999, "skip": 0, "take": 10 }
              ]
            }
            """,
            Parameters = [new NpOnDbCommandParam("accountId", "acc-42")]
        };

        RedisDbCommand parsed = RedisDbCommand.FromExecuteCommand(batchExec);
        Assert.Equal(ERedisCommand.Batch, parsed.CommandTypeTypeType);
        Assert.NotNull(parsed.BatchCommands);
        Assert.Equal(8, parsed.BatchCommands!.Count);

        Assert.Equal(When.NotExists, parsed.BatchCommands[0].WhenCondition);
        Assert.Equal(ERedisCommand.StringIncrement, parsed.BatchCommands[1].CommandTypeTypeType);
        Assert.Equal(5L, parsed.BatchCommands[1].IncrementBy);
        Assert.Equal(ERedisCommand.HashGet, parsed.BatchCommands[2].CommandTypeTypeType);
        Assert.Equal("acc-42", parsed.BatchCommands[2].Value.ToString());
        Assert.Equal(ERedisCommand.HashDelete, parsed.BatchCommands[3].CommandTypeTypeType);
        Assert.Equal(2, parsed.BatchCommands[3].Values!.Length);
        Assert.Equal(ERedisCommand.SortedSetAdd, parsed.BatchCommands[4].CommandTypeTypeType);
        Assert.Equal(1234.5d, parsed.BatchCommands[4].Score);
        Assert.Equal(ERedisCommand.SortedSetRemove, parsed.BatchCommands[5].CommandTypeTypeType);
        Assert.Equal(2, parsed.BatchCommands[5].Values!.Length);
        Assert.Equal(ERedisCommand.SortedSetRemoveRangeByScore, parsed.BatchCommands[6].CommandTypeTypeType);
        Assert.Equal(ERedisCommand.SortedSetRangeByScore, parsed.BatchCommands[7].CommandTypeTypeType);
        Assert.Equal(10L, parsed.BatchCommands[7].Take);
    }

    [Fact]
    public async Task RedisDriver_ExecuteOnDatabaseAsync_ShouldExecuteAllAtomicPrimitives()
    {
        var store = new InMemoryRedisStore();
        IDatabase fakeDb = InMemoryRedisDatabaseProxy.Create(store);
        await using var driver = new RedisDriver(new RedisConnectOption().SetConnectionString("localhost:6379"));

        // 1. SET ... NX (SetIfNotExists)
        var nxFirst = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateSetIfNotExists("catalog:ver", "1001")));
        Assert.True(nxFirst.Status);
        Assert.True(nxFirst.As<bool>());

        var nxSecond = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateSetIfNotExists("catalog:ver", "9999")));
        Assert.True(nxSecond.Status);
        Assert.False(nxSecond.As<bool>());

        var getVer = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("catalog:ver", ERedisCommand.Get)));
        Assert.Equal("1001", getVer.As<string>());

        // 2. StringIncrement (INCRBY)
        var incr1 = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateStringIncrement("seq:ver", 1, TimeSpan.FromMinutes(5))));
        Assert.True(incr1.Status);
        Assert.Equal(1L, incr1.As<long>());

        var incr2 = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateStringIncrement("seq:ver", 4)));
        Assert.Equal(5L, incr2.As<long>());

        // 3. Hash operations (HSET / HGET / HGETALL / HDEL)
        var hsetRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                new RedisDbCommand("perm:hash", [new HashEntry("acc-1", "v1"), new HashEntry("acc-2", "v2")])));
        Assert.True(hsetRes.Status);
        Assert.True(hsetRes.As<bool>());

        var hgetHit = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateHashGet("perm:hash", "acc-1")));
        Assert.True(hgetHit.Status);
        Assert.Equal("v1", hgetHit.As<string>());

        var hgetMiss = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateHashGet("perm:hash", "missing")));
        Assert.False(hgetMiss.Status);
        Assert.Equal(EDbError.RedisValueIsNull.GetDisplayName(), hgetMiss.ErrorMessage);

        var hgetAll = Assert.IsType<RedisHashWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("perm:hash", ERedisCommand.HashGetAll)));
        Assert.True(hgetAll.Status);
        Assert.Equal(2, hgetAll.Parent.Length);
        Assert.Equal("v2", hgetAll.Result["acc-2"].ValueAsObject);

        var hdelSingle = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateHashDelete("perm:hash", "acc-1")));
        Assert.True(hdelSingle.Status);
        Assert.Equal(1L, hdelSingle.As<long>());

        var hdelMulti = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateHashDelete("perm:hash", ["acc-2", "missing"])));
        Assert.Equal(1L, hdelMulti.As<long>());

        var hgetAllEmpty = Assert.IsType<RedisHashWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("perm:hash", ERedisCommand.HashGetAll)));
        Assert.False(hgetAllEmpty.Status);
        Assert.Equal(EDbError.RedisValueIsNull.GetDisplayName(), hgetAllEmpty.ErrorMessage);

        // 4. Set operations (SADD / SMEMBERS / SREM)
        var saddRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                new RedisDbCommand("disabled:set", ERedisCommand.SetAdd, [(RedisValue)"a1", (RedisValue)"a2"]).WithExpiry(TimeSpan.FromHours(1))));
        Assert.True(saddRes.Status);
        Assert.Equal(2L, saddRes.As<long>());

        var smembersRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("disabled:set", ERedisCommand.SetMembers)));
        Assert.True(smembersRes.Status);
        string[] setMembers = smembersRes.AsArray<string>()!.Select(x => x!).OrderBy(x => x).ToArray();
        Assert.Equal(["a1", "a2"], setMembers);

        var sremRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("disabled:set", ERedisCommand.SetRemove, (RedisValue)"a1")));
        Assert.Equal(1L, sremRes.As<long>());

        // 5. Sorted Set operations (ZADD / ZRANGEBYSCORE / ZREM / ZREMRANGEBYSCORE)
        await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateSortedSetAdd("revoked:zset", "old-sid", 100d));
        await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateSortedSetAdd("revoked:zset", "active-1", 200d));
        await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateSortedSetAdd("revoked:zset", "active-2", 300d));

        var zrangeActive = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                RedisDbCommand.CreateSortedSetRangeByScore("revoked:zset", minScore: 200d, maxScore: double.PositiveInfinity)));
        Assert.True(zrangeActive.Status);
        string[] activeIds = zrangeActive.AsArray<string>()!.Select(x => x!).ToArray();
        Assert.Equal(["active-1", "active-2"], activeIds);

        var zremRange = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                RedisDbCommand.CreateSortedSetRemoveRangeByScore("revoked:zset", double.NegativeInfinity, 150d)));
        Assert.Equal(1L, zremRange.As<long>());

        var zremSingle = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                RedisDbCommand.CreateSortedSetRemove("revoked:zset", "active-1")));
        Assert.Equal(1L, zremSingle.As<long>());

        var zrangeRemaining = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                RedisDbCommand.CreateSortedSetRangeByScore("revoked:zset")));
        string[] remainingIds = zrangeRemaining.AsArray<string>()!.Select(x => x!).ToArray();
        Assert.Equal(["active-2"], remainingIds);
    }

    [Fact]
    public async Task RedisDriver_ExecuteOnDatabaseAsync_BatchAndTableWrapperSerialization_ShouldWork()
    {
        var store = new InMemoryRedisStore();
        IDatabase fakeDb = InMemoryRedisDatabaseProxy.Create(store);
        await using var driver = new RedisDriver(new RedisConnectOption().SetConnectionString("localhost:6379"));

        var batchExec = new NpOnDbExecuteCommand
        {
            ExecType = EExecType.Query,
            CommandText = """
            {
              "ops": [
                { "op": "hset", "key": "u:1", "fields": { "name": "Alice" } },
                { "op": "zadd", "key": "z:1", "member": "m1", "score": 50 },
                { "op": "zadd", "key": "z:1", "member": "m2", "score": 100 },
                { "op": "zrangebyscore", "key": "z:1", "minScore": 60, "maxScore": 200 }
              ]
            }
            """
        };

        RedisDbCommand batchCmd = RedisDbCommand.FromExecuteCommand(batchExec);
        INpOnWrapperResult raw = await driver.ExecuteOnDatabaseAsync(fakeDb, batchCmd);
        Assert.True(raw.Status, raw.ErrorMessage);
        var table = Assert.IsType<RedisJsonTableWrapper>(raw);
        Assert.True(table.Status);
        Assert.Single(table.RowWrappers);
        Assert.Equal("m2", table.RowWrappers[0]!.GetRowWrapper()["value"].ValueAsObject);

        // Empty HashGet / SortedSetRangeByScore convert to empty RedisJsonTableWrapper (Status=true, 0 rows)
        INpOnWrapperResult emptyHget = await driver.ExecuteOnDatabaseAsync(
            fakeDb,
            RedisDbCommand.CreateHashGet("u:1", "missing"));
        var emptyTable = Assert.IsType<RedisJsonTableWrapper>(
            RedisJsonTableWrapper.FromExecuteResult(emptyHget, ERedisCommand.HashGet));
        Assert.True(emptyTable.Status);
        Assert.Empty(emptyTable.RowWrappers);

        // StringIncrement preserves integer value through RedisJsonTableWrapper
        INpOnWrapperResult incrRaw = await driver.ExecuteOnDatabaseAsync(
            fakeDb,
            RedisDbCommand.CreateStringIncrement("cnt:1", 7));
        var incrTable = Assert.IsType<RedisJsonTableWrapper>(
            RedisJsonTableWrapper.FromExecuteResult(incrRaw, ERedisCommand.StringIncrement));
        Assert.True(incrTable.Status);
        Assert.Equal("7", incrTable.RowWrappers[0]!.GetRowWrapper()["value"].ValueAsObject);

        // Connection failure preserves failure status
        var connFail = new RedisValueWrapper(new RedisValueContainer(RedisValue.Null)).SetFail(EDbError.Connection);
        var failedTable = RedisJsonTableWrapper.FromExecuteResult(connFail, ERedisCommand.HashGet);
        Assert.False(failedTable.Status);
    }

    [Fact]
    public async Task RedisFactoryWrapper_ValidationEmptyArraysAndOutageFastFail_ShouldBeSafe()
    {
        // Unreachable local port with abortConnect so fast-fail triggers deterministically without live Redis
        await using var wrapper = new RedisFactoryWrapper("127.0.0.1:16379,connectTimeout=50,abortConnect=true", connectionNumber: 1, isUseCaching: false);

        // Input validation
        await Assert.ThrowsAsync<ArgumentException>(() => wrapper.SetIfNotExistsAsync("", "1"));
        await Assert.ThrowsAsync<ArgumentException>(() => wrapper.StringIncrementAsync("   "));
        await Assert.ThrowsAsync<ArgumentException>(() => wrapper.HashGetAsync("key", ""));
        await Assert.ThrowsAsync<ArgumentException>(() => wrapper.HashSetEntryAsync("", "f", "v"));
        await Assert.ThrowsAsync<ArgumentException>(() => wrapper.SortedSetAddAsync("z", "", 1.0));

        // Empty array short-circuits without hitting network
        RedisValueWrapper? emptyHashDel = await wrapper.HashDeleteAsync("h", Array.Empty<string>());
        Assert.NotNull(emptyHashDel);
        Assert.True(emptyHashDel!.Status);
        Assert.Equal(0L, emptyHashDel.As<long>());

        RedisValueWrapper? emptySetAdd = await wrapper.SetAddAsync("s", Array.Empty<string>());
        Assert.NotNull(emptySetAdd);
        Assert.Equal(0L, emptySetAdd!.As<long>());

        RedisValueWrapper? emptyZRem = await wrapper.SortedSetRemoveAsync("z", Array.Empty<string>());
        Assert.NotNull(emptyZRem);
        Assert.Equal(0L, emptyZRem!.As<long>());

        // Fast-fail outage handling preserves typed wrapper and Connection error message
        RedisHashWrapper? hashAllOutage = await wrapper.HashGetAllAsync("perm:hash");
        Assert.NotNull(hashAllOutage);
        Assert.False(hashAllOutage!.Status);
        Assert.Equal(EDbError.Connection.GetDisplayName(), hashAllOutage.ErrorMessage);

        RedisValueWrapper? nxOutage = await wrapper.SetIfNotExistsAsync("catalog:ver", "100");
        Assert.NotNull(nxOutage);
        Assert.False(nxOutage!.Status);
        Assert.Equal(EDbError.Connection.GetDisplayName(), nxOutage.ErrorMessage);

        RedisValueWrapper? zrangeOutage = await wrapper.SortedSetRangeByScoreAsync("revoked:zset", 0, 100);
        Assert.NotNull(zrangeOutage);
        Assert.False(zrangeOutage!.Status);
        Assert.Equal(EDbError.Connection.GetDisplayName(), zrangeOutage.ErrorMessage);
    }

    [Fact]
    public async Task RedisDriver_InvalidCommandAndDisposal_ShouldFailCleanly()
    {
        var driver = new RedisDriver(new RedisConnectOption().SetConnectionString("127.0.0.1:16379,connectTimeout=50,abortConnect=true"));

        INpOnWrapperResult unsupported = await driver.Execute(new NpOnDbCommand(EDb.Postgres, "SELECT 1"));
        Assert.False(unsupported.Status);

        await driver.DisposeAsync();
        await driver.DisconnectAsync(); // idempotent after disposal

        INpOnWrapperResult afterDispose = await driver.Execute(RedisDbCommand.CreateHashGet("k", "f"));
        Assert.False(afterDispose.Status);
        Assert.Equal(EDbError.Connection.GetDisplayName(), afterDispose.ErrorMessage);
    }

    private sealed class InMemoryRedisStore
    {
        public ConcurrentDictionary<string, string> Strings { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, ConcurrentDictionary<string, string>> Hashes { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, HashSet<string>> Sets { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, Dictionary<string, double>> SortedSets { get; } = new(StringComparer.Ordinal);
    }

    private class InMemoryRedisDatabaseProxy : DispatchProxy
    {
        protected InMemoryRedisStore Store { get; private set; } = null!;

        public static IDatabase Create(InMemoryRedisStore store)
        {
            object proxy = Create<IDatabase, InMemoryRedisDatabaseProxy>();
            ((InMemoryRedisDatabaseProxy)proxy).Store = store;
            return (IDatabase)proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            args ??= [];

            if (targetMethod.Name == nameof(IDatabase.CreateBatch))
            {
                return InMemoryRedisBatchProxy.Create(Store);
            }

            return ExecuteMethod(Store, targetMethod, args);
        }

        protected static object? ExecuteMethod(InMemoryRedisStore store, MethodInfo targetMethod, object?[] args)
        {
            switch (targetMethod.Name)
            {
                case nameof(IDatabaseAsync.StringSetAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    string val = ((RedisValue)args[1]!).ToString();
                    When when = args.Length > 3 && args[3] is When w ? w : When.Always;
                    if (when == When.NotExists)
                    {
                        return Task.FromResult(store.Strings.TryAdd(key, val));
                    }

                    store.Strings[key] = val;
                    return Task.FromResult(true);
                }

                case nameof(IDatabaseAsync.StringGetAsync):
                {
                    if (args[0] is RedisKey[] keys)
                    {
                        var values = keys.Select(k => store.Strings.TryGetValue(k.ToString(), out string? v) ? (RedisValue)v : RedisValue.Null).ToArray();
                        return Task.FromResult(values);
                    }
                    string key = ((RedisKey)args[0]!).ToString();
                    return Task.FromResult(store.Strings.TryGetValue(key, out string? found) ? (RedisValue)found : RedisValue.Null);
                }

                case nameof(IDatabaseAsync.StringIncrementAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    long delta = (long)args[1]!;
                    string updated = store.Strings.AddOrUpdate(
                        key,
                        _ => delta.ToString(),
                        (_, existing) => (long.Parse(existing) + delta).ToString());
                    return Task.FromResult(long.Parse(updated));
                }

                case nameof(IDatabaseAsync.KeyExpireAsync):
                    return Task.FromResult(true);

                case nameof(IDatabaseAsync.HashSetAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    var map = store.Hashes.GetOrAdd(key, _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
                    if (args[1] is HashEntry[] entries)
                    {
                        foreach (HashEntry e in entries)
                            map[e.Name.ToString()] = e.Value.ToString();
                        return Task.CompletedTask;
                    }
                    return Task.FromResult(true);
                }

                case nameof(IDatabaseAsync.HashGetAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    store.Hashes.TryGetValue(key, out var map);
                    if (args[1] is RedisValue[] fields)
                    {
                        var res = fields.Select(f =>
                            map != null && map.TryGetValue(f.ToString(), out string? v) ? (RedisValue)v : RedisValue.Null).ToArray();
                        return Task.FromResult(res);
                    }
                    string field = ((RedisValue)args[1]!).ToString();
                    return Task.FromResult(map != null && map.TryGetValue(field, out string? val) ? (RedisValue)val : RedisValue.Null);
                }

                case nameof(IDatabaseAsync.HashGetAllAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    if (!store.Hashes.TryGetValue(key, out var map) || map.Count == 0)
                        return Task.FromResult(Array.Empty<HashEntry>());
                    return Task.FromResult(map.Select(kvp => new HashEntry(kvp.Key, kvp.Value)).ToArray());
                }

                case nameof(IDatabaseAsync.HashDeleteAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    if (!store.Hashes.TryGetValue(key, out var map))
                    {
                        return args[1] is RedisValue[] ? Task.FromResult(0L) : Task.FromResult(false);
                    }

                    if (args[1] is RedisValue[] fields)
                    {
                        long count = 0;
                        foreach (var f in fields)
                        {
                            if (map.TryRemove(f.ToString(), out _))
                                count++;
                        }
                        return Task.FromResult(count);
                    }

                    return Task.FromResult(map.TryRemove(((RedisValue)args[1]!).ToString(), out _));
                }

                case nameof(IDatabaseAsync.SetAddAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    var set = store.Sets.GetOrAdd(key, _ => new HashSet<string>(StringComparer.Ordinal));
                    lock (set)
                    {
                        if (args[1] is RedisValue[] vals)
                        {
                            long added = 0;
                            foreach (var v in vals)
                            {
                                if (set.Add(v.ToString()))
                                    added++;
                            }
                            return Task.FromResult(added);
                        }
                        return Task.FromResult(set.Add(((RedisValue)args[1]!).ToString()));
                    }
                }

                case nameof(IDatabaseAsync.SetRemoveAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    if (!store.Sets.TryGetValue(key, out var set))
                        return args[1] is RedisValue[] ? Task.FromResult(0L) : Task.FromResult(false);

                    lock (set)
                    {
                        if (args[1] is RedisValue[] vals)
                        {
                            long removed = 0;
                            foreach (var v in vals)
                            {
                                if (set.Remove(v.ToString()))
                                    removed++;
                            }
                            return Task.FromResult(removed);
                        }
                        return Task.FromResult(set.Remove(((RedisValue)args[1]!).ToString()));
                    }
                }

                case nameof(IDatabaseAsync.SetMembersAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    if (!store.Sets.TryGetValue(key, out var set))
                        return Task.FromResult(Array.Empty<RedisValue>());
                    lock (set)
                    {
                        return Task.FromResult(set.Select(x => (RedisValue)x).ToArray());
                    }
                }

                case nameof(IDatabaseAsync.SortedSetAddAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    var zset = store.SortedSets.GetOrAdd(key, _ => new Dictionary<string, double>(StringComparer.Ordinal));
                    lock (zset)
                    {
                        if (args[1] is SortedSetEntry[] entries)
                        {
                            long added = 0;
                            foreach (var entry in entries)
                            {
                                string m = entry.Element.ToString();
                                if (!zset.ContainsKey(m))
                                    added++;
                                zset[m] = entry.Score;
                            }
                            return Task.FromResult(added);
                        }

                        string member = ((RedisValue)args[1]!).ToString();
                        double score = (double)args[2]!;
                        bool isNew = !zset.ContainsKey(member);
                        zset[member] = score;
                        return Task.FromResult(isNew);
                    }
                }

                case nameof(IDatabaseAsync.SortedSetRemoveAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    if (!store.SortedSets.TryGetValue(key, out var zset))
                        return args[1] is RedisValue[] ? Task.FromResult(0L) : Task.FromResult(false);

                    lock (zset)
                    {
                        if (args[1] is RedisValue[] vals)
                        {
                            long removed = 0;
                            foreach (var v in vals)
                            {
                                if (zset.Remove(v.ToString()))
                                    removed++;
                            }
                            return Task.FromResult(removed);
                        }
                        return Task.FromResult(zset.Remove(((RedisValue)args[1]!).ToString()));
                    }
                }

                case nameof(IDatabaseAsync.SortedSetRangeByScoreAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    if (!store.SortedSets.TryGetValue(key, out var zset))
                        return Task.FromResult(Array.Empty<RedisValue>());

                    double min = (double)args[1]!;
                    double max = (double)args[2]!;
                    Exclude exclude = (Exclude)args[3]!;
                    Order order = (Order)args[4]!;
                    long skip = (long)args[5]!;
                    long take = (long)args[6]!;

                    lock (zset)
                    {
                        IEnumerable<KeyValuePair<string, double>> q = zset.Where(kvp => MatchesScore(kvp.Value, min, max, exclude));
                        q = order == Order.Descending
                            ? q.OrderByDescending(x => x.Value).ThenByDescending(x => x.Key, StringComparer.Ordinal)
                            : q.OrderBy(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal);
                        if (skip > 0)
                            q = q.Skip((int)skip);
                        if (take >= 0)
                            q = q.Take((int)take);
                        return Task.FromResult(q.Select(x => (RedisValue)x.Key).ToArray());
                    }
                }

                case nameof(IDatabaseAsync.SortedSetRemoveRangeByScoreAsync):
                {
                    string key = ((RedisKey)args[0]!).ToString();
                    if (!store.SortedSets.TryGetValue(key, out var zset))
                        return Task.FromResult(0L);

                    double min = (double)args[1]!;
                    double max = (double)args[2]!;
                    Exclude exclude = (Exclude)args[3]!;

                    lock (zset)
                    {
                        string[] toRemove = zset.Where(kvp => MatchesScore(kvp.Value, min, max, exclude))
                            .Select(kvp => kvp.Key)
                            .ToArray();
                        foreach (string m in toRemove)
                            zset.Remove(m);
                        return Task.FromResult((long)toRemove.Length);
                    }
                }

                default:
                    throw new NotSupportedException($"Unexpected Redis method in fake: {targetMethod.Name}");
            }
        }

        private static bool MatchesScore(double score, double min, double max, Exclude exclude)
        {
            bool lowOk = (exclude & Exclude.Start) != 0 ? score > min : score >= min;
            bool highOk = (exclude & Exclude.Stop) != 0 ? score < max : score <= max;
            return lowOk && highOk;
        }
    }

    private class InMemoryRedisBatchProxy : InMemoryRedisDatabaseProxy
    {
        private readonly List<(MethodInfo Method, object?[] Args, object Tcs, Type ResultType)> _queued = [];

        public new static IBatch Create(InMemoryRedisStore store)
        {
            object proxy = Create<IBatch, InMemoryRedisBatchProxy>();
            ((InMemoryRedisBatchProxy)proxy).SetStore(store);
            return (IBatch)proxy;
        }

        private void SetStore(InMemoryRedisStore store)
        {
            typeof(InMemoryRedisDatabaseProxy)
                .GetProperty(nameof(Store), BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(this, store);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            args ??= [];

            if (targetMethod.Name == nameof(IBatch.Execute))
            {
                foreach (var item in _queued)
                {
                    try
                    {
                        object? taskObj = ExecuteMethod(Store, item.Method, item.Args);
                        if (item.ResultType == typeof(void))
                        {
                            ((TaskCompletionSource)item.Tcs).SetResult();
                        }
                        else
                        {
                            object result = taskObj!.GetType().GetProperty("Result")!.GetValue(taskObj)!;
                            item.Tcs.GetType().GetMethod("SetResult")!.Invoke(item.Tcs, [result]);
                        }
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException($"Batch fake failed at {item.Method.Name}: {ex}", ex);
                    }
                }
                return null;
            }

            Type retType = targetMethod.ReturnType;
            if (retType.IsGenericType && retType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                Type inner = retType.GetGenericArguments()[0];
                Type tcsType = typeof(TaskCompletionSource<>).MakeGenericType(inner);
                object tcs = Activator.CreateInstance(tcsType)!;
                _queued.Add((targetMethod, args, tcs, inner));
                return tcsType.GetProperty("Task")!.GetValue(tcs);
            }

            var voidTcs = new TaskCompletionSource();
            _queued.Add((targetMethod, args, voidTcs, typeof(void)));
            return voidTcs.Task;
        }
    }
}
