using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Common.Extensions.NpOn.BaseDbFactory.Broadcasts;
using Common.Extensions.NpOn.CommonBaseDomain;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.Connections;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.Saga;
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
        Assert.Equal(ERedisExpiryMode.WhenNoExpiry, incrCmd.ExpiryMode);
        Assert.Equal(EDbAccessMode.Write, incrCmd.AccessMode);

        var incrSliding = RedisDbCommand.CreateStringIncrement("acc:ver", 1, TimeSpan.FromMinutes(5), ERedisExpiryMode.Always);
        Assert.Equal(ERedisExpiryMode.Always, incrSliding.ExpiryMode);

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
        Assert.Equal(ERedisExpiryMode.Always, zaddCmd.ExpiryMode);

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
    public void RedisDbCommand_FromExecuteCommand_ShouldParseNewJsonDescriptorsAndPreserveSaddExpiry()
    {
        var batchExec = new NpOnDbExecuteCommand
        {
            ExecType = EExecType.Query,
            CommandText = """
            {
              "ops": [
                { "op": "setnx", "key": "cat:ver", "value": "100" },
                { "op": "incrby", "key": "cat:seq", "by": 5, "ttlSeconds": 120 },
                { "op": "sadd", "key": "disabled:set", "members": ["u1", "u2"], "ttlSeconds": 300, "expiryMode": "nx" },
                { "op": "hget", "key": "acc:hash", "field": "@accountId" },
                { "op": "hdel", "key": "acc:hash", "fields": ["f1", "f2"] },
                { "op": "zadd", "key": "rev:z", "member": "sid-1", "score": 1234.5, "ttlSeconds": 600, "expireWhen": "fixed" },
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
        Assert.Equal(9, parsed.BatchCommands!.Count);

        Assert.Equal(When.NotExists, parsed.BatchCommands[0].WhenCondition);

        Assert.Equal(ERedisCommand.StringIncrement, parsed.BatchCommands[1].CommandTypeTypeType);
        Assert.Equal(5L, parsed.BatchCommands[1].IncrementBy);
        Assert.Equal(TimeSpan.FromSeconds(120), parsed.BatchCommands[1].Expiry);
        Assert.Equal(ERedisExpiryMode.WhenNoExpiry, parsed.BatchCommands[1].ExpiryMode);

        // Regression check: JSON "sadd" must preserve ttlSeconds expiry and expiryMode
        Assert.Equal(ERedisCommand.SetAdd, parsed.BatchCommands[2].CommandTypeTypeType);
        Assert.Equal(2, parsed.BatchCommands[2].Values!.Length);
        Assert.Equal(TimeSpan.FromSeconds(300), parsed.BatchCommands[2].Expiry);
        Assert.Equal(ERedisExpiryMode.WhenNoExpiry, parsed.BatchCommands[2].ExpiryMode);

        Assert.Equal(ERedisCommand.HashGet, parsed.BatchCommands[3].CommandTypeTypeType);
        Assert.Equal("acc-42", parsed.BatchCommands[3].Value.ToString());
        Assert.Equal(ERedisCommand.HashDelete, parsed.BatchCommands[4].CommandTypeTypeType);
        Assert.Equal(2, parsed.BatchCommands[4].Values!.Length);

        Assert.Equal(ERedisCommand.SortedSetAdd, parsed.BatchCommands[5].CommandTypeTypeType);
        Assert.Equal(1234.5d, parsed.BatchCommands[5].Score);
        Assert.Equal(TimeSpan.FromSeconds(600), parsed.BatchCommands[5].Expiry);
        Assert.Equal(ERedisExpiryMode.WhenNoExpiry, parsed.BatchCommands[5].ExpiryMode);

        Assert.Equal(ERedisCommand.SortedSetRemove, parsed.BatchCommands[6].CommandTypeTypeType);
        Assert.Equal(2, parsed.BatchCommands[6].Values!.Length);
        Assert.Equal(ERedisCommand.SortedSetRemoveRangeByScore, parsed.BatchCommands[7].CommandTypeTypeType);
        Assert.Equal(ERedisCommand.SortedSetRangeByScore, parsed.BatchCommands[8].CommandTypeTypeType);
        Assert.Equal(10L, parsed.BatchCommands[8].Take);
    }

    [Fact]
    public async Task RedisDriver_ExecuteOnDatabaseAsync_ShouldExecuteAllAtomicPrimitivesViaLuaWhenExpiring()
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

        // 2. StringIncrement with expiry -> Atomic Lua script (default WhenNoExpiry fixed-window!)
        var incr1 = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateStringIncrement("seq:ver", 1, TimeSpan.FromMinutes(5))));
        Assert.True(incr1.Status);
        Assert.Equal(1L, incr1.As<long>());
        Assert.Equal(300_000L, store.KeyExpiriesMs["seq:ver"]);

        // Second increment with WhenNoExpiry must NOT reset existing TTL (fixed window)
        var incrFixed = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateStringIncrement("seq:ver", 2, TimeSpan.FromMinutes(10), ERedisExpiryMode.WhenNoExpiry)));
        Assert.Equal(3L, incrFixed.As<long>());
        Assert.Equal(300_000L, store.KeyExpiriesMs["seq:ver"]);

        // Third increment with Always MUST refresh TTL (sliding window)
        var incrSliding = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateStringIncrement("seq:ver", 2, TimeSpan.FromMinutes(10), ERedisExpiryMode.Always)));
        Assert.Equal(5L, incrSliding.As<long>());
        Assert.Equal(600_000L, store.KeyExpiriesMs["seq:ver"]);

        // 3. Hash operations (HSET with atomic Lua expiry / HGET / HGETALL / HDEL)
        var hsetRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                new RedisDbCommand("perm:hash", [new HashEntry("acc-1", "v1"), new HashEntry("acc-2", "v2")], TimeSpan.FromSeconds(90))));
        Assert.True(hsetRes.Status);
        Assert.True(hsetRes.As<bool>());
        Assert.Equal(90_000L, store.KeyExpiriesMs["perm:hash"]);

        // Fixed-window hash update keeps existing TTL
        await driver.ExecuteOnDatabaseAsync(
            fakeDb,
            new RedisDbCommand("perm:hash", [new HashEntry("acc-3", "v3")], TimeSpan.FromSeconds(180))
                .WithExpiryMode(ERedisExpiryMode.WhenNoExpiry));
        Assert.Equal(90_000L, store.KeyExpiriesMs["perm:hash"]);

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
        Assert.Equal(3, hgetAll.Parent.Length);
        Assert.Equal("v2", hgetAll.Result["acc-2"].ValueAsObject);

        var hdelSingle = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateHashDelete("perm:hash", "acc-1")));
        Assert.True(hdelSingle.Status);
        Assert.Equal(1L, hdelSingle.As<long>());

        var hdelMulti = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateHashDelete("perm:hash", ["acc-2", "acc-3", "missing"])));
        Assert.Equal(2L, hdelMulti.As<long>());

        var hgetAllEmpty = Assert.IsType<RedisHashWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("perm:hash", ERedisCommand.HashGetAll)));
        Assert.False(hgetAllEmpty.Status);
        Assert.Equal(EDbError.RedisValueIsNull.GetDisplayName(), hgetAllEmpty.ErrorMessage);

        // 4. Set operations (SADD with atomic Lua expiry / SMEMBERS / SREM)
        var saddRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(
                fakeDb,
                new RedisDbCommand("disabled:set", ERedisCommand.SetAdd, [(RedisValue)"a1", (RedisValue)"a2"]).WithExpiry(TimeSpan.FromHours(1))));
        Assert.True(saddRes.Status);
        Assert.Equal(2L, saddRes.As<long>());
        Assert.Equal(3_600_000L, store.KeyExpiriesMs["disabled:set"]);

        var smembersRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("disabled:set", ERedisCommand.SetMembers)));
        Assert.True(smembersRes.Status);
        string[] setMembers = smembersRes.AsArray<string>()!.Select(x => x!).OrderBy(x => x).ToArray();
        Assert.Equal(["a1", "a2"], setMembers);

        var sremRes = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, new RedisDbCommand("disabled:set", ERedisCommand.SetRemove, (RedisValue)"a1")));
        Assert.Equal(1L, sremRes.As<long>());

        // 5. Sorted Set operations (ZADD with atomic Lua expiry + When.NotExists / ZRANGEBYSCORE / ZREM / ZREMRANGEBYSCORE)
        var zadd1 = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateSortedSetAdd("revoked:zset", "old-sid", 100d, TimeSpan.FromMinutes(30))));
        Assert.Equal(1L, zadd1.As<long>());
        Assert.Equal(1_800_000L, store.KeyExpiriesMs["revoked:zset"]);

        // ZADD NX with existing member does not overwrite score
        var zaddNxDup = Assert.IsType<RedisValueWrapper>(
            await driver.ExecuteOnDatabaseAsync(fakeDb, RedisDbCommand.CreateSortedSetAdd("revoked:zset", "old-sid", 999d, TimeSpan.FromMinutes(60), When.NotExists).WithExpiryMode(ERedisExpiryMode.WhenNoExpiry)));
        Assert.Equal(0L, zaddNxDup.As<long>());
        Assert.Equal(100d, store.SortedSets["revoked:zset"]["old-sid"]);
        Assert.Equal(1_800_000L, store.KeyExpiriesMs["revoked:zset"]);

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

        // CRITICAL INVARIANT: ZERO non-atomic 2-step KeyExpireAsync calls — all expiring mutations ran via Lua!
        Assert.Equal(0, store.KeyExpireCallCount);
        Assert.Contains(store.ScriptEvaluations, e => e.Script == RedisDriver.AtomicStringIncrementWithExpiryScript);
        Assert.Contains(store.ScriptEvaluations, e => e.Script == RedisDriver.AtomicHashSetWithExpiryScript);
        Assert.Contains(store.ScriptEvaluations, e => e.Script == RedisDriver.AtomicSetAddWithExpiryScript);
        Assert.Contains(store.ScriptEvaluations, e => e.Script == RedisDriver.AtomicSortedSetAddWithExpiryScript);
    }

    [Fact]
    public async Task RedisDriver_ExecuteOnDatabaseAsync_BatchWithExpiries_ShouldUseAtomicLuaWithoutKeyExpire()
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
                { "op": "hset", "key": "u:1", "fields": { "name": "Alice" }, "ttlSeconds": 60 },
                { "op": "sadd", "key": "s:1", "members": ["m1", "m2"], "ttlSeconds": 120 },
                { "op": "incrby", "key": "c:1", "by": 3, "ttlSeconds": 90 },
                { "op": "zadd", "key": "z:1", "member": "m1", "score": 50, "ttlSeconds": 180 },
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

        // Verify batch expiring ops ran via atomic Lua scripts and preserved every TTL (including sadd!)
        Assert.Equal(0, store.KeyExpireCallCount);
        Assert.Equal(60_000L, store.KeyExpiriesMs["u:1"]);
        Assert.Equal(120_000L, store.KeyExpiriesMs["s:1"]);
        Assert.Equal(90_000L, store.KeyExpiriesMs["c:1"]);
        Assert.Equal(180_000L, store.KeyExpiriesMs["z:1"]);
        Assert.Equal("3", store.Strings["c:1"]);
        Assert.Equal(2, store.Sets["s:1"].Count);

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
    public async Task IRedisFactoryWrapper_SemVer300Compatibility_LegacyImplementerCompilesAndUsesDimDefaults()
    {
        IRedisFactoryWrapper legacy = new LegacyV300RedisFactoryWrapper();
        IRedisAtomicOperations atomicView = legacy;

        // Original 3.0.0 methods work unchanged
        RedisValueWrapper? getRes = await legacy.Get("k");
        Assert.NotNull(getRes);
        Assert.False(getRes!.Status);

        // All new atomic primitives provide safe NotSupportedException DIMs without breaking 3.0.0 implementers
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.SetIfNotExistsAsync("k", "v"));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.StringIncrementAsync("k", 1, TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.StringIncrementAsync("k", 1, TimeSpan.FromSeconds(5), ERedisExpiryMode.Always));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.HashGetAsync("k", "f"));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.HashSetEntryAsync("k", "f", "v"));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.HashSetAsync("k", new Dictionary<string, string> { ["f"] = "v" }));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.HashGetAllAsync("k"));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.HashDeleteAsync("k", "f"));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.SetAddAsync("k", "m"));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.SetMembersAsync("k"));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.SortedSetAddAsync("k", "m", 1.0));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.SortedSetRangeByScoreAsync("k", 0, 10, ERedisScoreExclude.Start, ERedisSortOrder.Descending));
        await Assert.ThrowsAsync<NotSupportedException>(() => atomicView.SortedSetRemoveRangeByScoreAsync("k", 0, 10, ERedisScoreExclude.Both));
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

        // Empty array / dictionary short-circuits without hitting network
        RedisValueWrapper? emptyHashDict = await wrapper.HashSetAsync("h", new Dictionary<string, string>());
        Assert.NotNull(emptyHashDict);
        Assert.True(emptyHashDict!.Status);
        Assert.True(emptyHashDict.As<bool>());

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

        RedisValueWrapper? zrangeOutage = await wrapper.SortedSetRangeByScoreAsync("revoked:zset", 0, 100, ERedisScoreExclude.Start);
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

    [Fact]
    public void PostgresSagaMigrations_ShouldProvideEmbeddedFallbackWhenContentFileMissing()
    {
        string embeddedSql = PostgresSagaMigrations.ReadEmbeddedCoreMigrationSql();
        Assert.Contains("CREATE TABLE IF NOT EXISTS", embeddedSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("saga_outbox", embeddedSql, StringComparison.OrdinalIgnoreCase);

        string emptyDir = Path.Combine(Path.GetTempPath(), $"npon-saga-mig-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyDir);
        try
        {
            string fallbackSql = PostgresSagaMigrations.ReadCoreMigrationSql(emptyDir);
            Assert.Equal(embeddedSql, fallbackSql);
        }
        finally
        {
            Directory.Delete(emptyDir, recursive: true);
        }
    }

    /// <summary>
    /// Simulates an external 3.0.0 consumer/mock that only implements the original 3.0.0 IRedisFactoryWrapper methods.
    /// Must compile cleanly via IRedisAtomicOperations Default Interface Methods.
    /// </summary>
    private sealed class LegacyV300RedisFactoryWrapper : IRedisFactoryWrapper
    {
        public string? FactoryOptionCode => "legacy-v300";
        public EDb GetDbType() => EDb.Redis;
        public Task<INpOnWrapperResult?> GetAsBaseResult(string key) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> SetAsBaseResult(string key, string value, TimeSpan? expiry = null) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> DeleteAsBaseResult(string key) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<RedisValueWrapper?> Get(string key) => Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer(RedisValue.Null)));
        public Task<RedisValueWrapper?> Set(string key, string value, TimeSpan? expiry = null) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> Delete(string key) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<INpOnWrapperResult?> GetManyAsBaseResult(params string[] keys) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> SetManyAsBaseResult(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> DeleteManyAsBaseResult(params string[] keys) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<RedisValueWrapper?> GetMany(params string[] keys) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> SetMany(Dictionary<string, string> keyValues, TimeSpan? expiry = null) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> DeleteMany(params string[] keys) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> CustomizeString(string commandText) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<RedisValueWrapper?> CustomizeCommand(INpOnDbCommand command) => Task.FromResult<RedisValueWrapper?>(null);
        public Task<INpOnWrapperResult?> CustomizeStringAsBaseResult(string commandText) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> CustomizeCommandAsBaseResult(INpOnDbCommand command) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> Publish(string channel) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> Subscribe(BaseBroadcastMessage message) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> ExecuteAsync(IBaseNpOnDbCommand dbCommand) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> ExecuteAsync(string queryString, List<INpOnDbCommandParam> parameters) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<List<T>> QueryAsync<T>(IBaseNpOnDbCommand dbCommand) where T : class => Task.FromResult(new List<T>());
        public Task<List<T>> QueryAsync<T>(string queryString, List<INpOnDbCommandParam>? parameters = null) where T : class => Task.FromResult(new List<T>());
        public Task<INpOnWrapperResult?> ExecuteFuncParams(string funcName, List<INpOnDbCommandParam>? parameters) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?> ExecuteWithTransaction(IEnumerable<IBaseNpOnDbCommand> commands) => Task.FromResult<Dictionary<IBaseNpOnDbCommand, INpOnWrapperResult>?>(null);
        public IBaseNpOnDbCommand CommandBuilder<T>(IEnumerable<T> domains, ERepositoryAction actionType, bool isUseDefaultWhenNull = false) where T : BaseDomain => new NpOnDbCommand(EDb.Redis, string.Empty);
        public Task<INpOnWrapperResult?> Add<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> Update<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> Merge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> Delete<T>(IEnumerable<T> domains) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> BulkCopy(INpOnTableWrapper table, string tableName) => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> BulkCopy<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(null);
        public Task<INpOnWrapperResult?> BulkMerge<T>(IEnumerable<T> domains, bool isUseDefaultWhenNull = false) where T : BaseDomain => Task.FromResult<INpOnWrapperResult?>(null);
    }

    private sealed class InMemoryRedisStore
    {
        public ConcurrentDictionary<string, string> Strings { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, ConcurrentDictionary<string, string>> Hashes { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, HashSet<string>> Sets { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, Dictionary<string, double>> SortedSets { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, long> KeyExpiriesMs { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<(string Script, string[] Keys, RedisValue[] Args)> ScriptEvaluations { get; } = new();
        public int KeyExpireCallCount;

        public void ApplyAtomicExpiry(string key, long ttlMs, int expiryMode)
        {
            if (ttlMs <= 0)
                return;

            if (expiryMode == (int)ERedisExpiryMode.WhenNoExpiry)
            {
                KeyExpiriesMs.TryAdd(key, ttlMs);
            }
            else
            {
                KeyExpiriesMs[key] = ttlMs;
            }
        }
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
                case nameof(IDatabaseAsync.ScriptEvaluateAsync):
                    return ExecuteLuaScript(store, (string)args[0]!, (RedisKey[]?)args[1] ?? [], (RedisValue[]?)args[2] ?? []);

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
                        _ => delta.ToString(CultureInfo.InvariantCulture),
                        (_, existing) => (long.Parse(existing, CultureInfo.InvariantCulture) + delta).ToString(CultureInfo.InvariantCulture));
                    return Task.FromResult(long.Parse(updated, CultureInfo.InvariantCulture));
                }

                case nameof(IDatabaseAsync.KeyExpireAsync):
                    Interlocked.Increment(ref store.KeyExpireCallCount);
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

        private static Task<RedisResult> ExecuteLuaScript(
            InMemoryRedisStore store,
            string script,
            RedisKey[] keys,
            RedisValue[] argv)
        {
            store.ScriptEvaluations.Enqueue((script, keys.Select(k => k.ToString()).ToArray(), argv));
            string key = keys[0].ToString();

            if (script == RedisDriver.AtomicStringIncrementWithExpiryScript)
            {
                long delta = (long)argv[0];
                long ttlMs = (long)argv[1];
                int expiryMode = (int)argv[2];
                string updated = store.Strings.AddOrUpdate(
                    key,
                    _ => delta.ToString(CultureInfo.InvariantCulture),
                    (_, existing) => (long.Parse(existing, CultureInfo.InvariantCulture) + delta).ToString(CultureInfo.InvariantCulture));
                store.ApplyAtomicExpiry(key, ttlMs, expiryMode);
                return Task.FromResult(RedisResult.Create(long.Parse(updated, CultureInfo.InvariantCulture)));
            }

            if (script == RedisDriver.AtomicHashSetWithExpiryScript)
            {
                long ttlMs = (long)argv[0];
                int expiryMode = (int)argv[1];
                var map = store.Hashes.GetOrAdd(key, _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
                for (int i = 2; i + 1 < argv.Length; i += 2)
                {
                    map[argv[i].ToString()] = argv[i + 1].ToString();
                }
                store.ApplyAtomicExpiry(key, ttlMs, expiryMode);
                return Task.FromResult(RedisResult.Create(1L));
            }

            if (script == RedisDriver.AtomicSetAddWithExpiryScript)
            {
                long ttlMs = (long)argv[0];
                int expiryMode = (int)argv[1];
                var set = store.Sets.GetOrAdd(key, _ => new HashSet<string>(StringComparer.Ordinal));
                long added = 0;
                lock (set)
                {
                    for (int i = 2; i < argv.Length; i++)
                    {
                        if (set.Add(argv[i].ToString()))
                            added++;
                    }
                }
                store.ApplyAtomicExpiry(key, ttlMs, expiryMode);
                return Task.FromResult(RedisResult.Create(added));
            }

            if (script == RedisDriver.AtomicSortedSetAddWithExpiryScript)
            {
                long ttlMs = (long)argv[0];
                int expiryMode = (int)argv[1];
                string whenFlag = argv[2].ToString();
                var zset = store.SortedSets.GetOrAdd(key, _ => new Dictionary<string, double>(StringComparer.Ordinal));
                long added = 0;
                lock (zset)
                {
                    for (int i = 3; i + 1 < argv.Length; i += 2)
                    {
                        double score = ParseRedisScore(argv[i].ToString());
                        string member = argv[i + 1].ToString();
                        bool exists = zset.ContainsKey(member);
                        if (whenFlag == "NX" && exists) continue;
                        if (whenFlag == "XX" && !exists) continue;
                        if (!exists) added++;
                        zset[member] = score;
                    }
                }
                store.ApplyAtomicExpiry(key, ttlMs, expiryMode);
                return Task.FromResult(RedisResult.Create(added));
            }

            throw new NotSupportedException($"Unexpected Lua script in fake: {script}");
        }

        private static double ParseRedisScore(string raw) => raw switch
        {
            "+inf" => double.PositiveInfinity,
            "-inf" => double.NegativeInfinity,
            _ => double.Parse(raw, CultureInfo.InvariantCulture)
        };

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
