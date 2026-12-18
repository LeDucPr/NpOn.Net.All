using Common.Extensions.NpOn.BaseDbFactory.Broadcasts;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.CommonDb.Connections;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.Connections;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.DbFactories.NpOn.RedisFactory.FactoryResults;
using Common.Infrastructures.NpOn.RedisExtCm.Commands;
using Common.Infrastructures.NpOn.RedisExtCm.Connections;
using Common.Infrastructures.NpOn.RedisExtCm.Results;
using StackExchange.Redis;

namespace Common.Infrastructures.DbFactories.NpOn.RedisFactory;

public class RedisFactoryWrapper : BaseDbFactoryWrapper, IRedisFactoryWrapper
{
    private static readonly TimeSpan OutageCooldown = TimeSpan.FromSeconds(2);
    private long _circuitOpenUntilUtcTicks;

    public RedisFactoryWrapper(
        string openConnectString, int connectionNumber = 1, bool isUseCaching = true)
    {
        DbType = EDb.Redis;
        Factory = new RedisDriverFactory(
            new RedisConnectOption()
                .SetConnectionString(openConnectString),
            connectionNumber);
        if (isUseCaching)
            this.AddToDbFactoryWrapperCache();
    }

    public RedisFactoryWrapper(
        INpOnConnectOption connectOption, int connectionNumber = 1, bool isUseCaching = true)
    {
        DbType = EDb.Redis;
        if (connectOption is not RedisConnectOption)
            throw new ArgumentException("connectOption must be a RedisConnectOption");
        Factory = new RedisDriverFactory(connectOption, connectionNumber);
        if (isUseCaching)
            this.AddToDbFactoryWrapperCache();
    }

    public override async Task<INpOnWrapperResult?> Execute(NpOnDbExecuteCommand npOnExecuteCommand)
    {
        ArgumentNullException.ThrowIfNull(npOnExecuteCommand);
        RedisDbCommand redisCommand = RedisDbCommand.FromExecuteCommand(npOnExecuteCommand);
        INpOnWrapperResult? rawResult = await ExecuteRedisFastFailAsync(redisCommand).ConfigureAwait(false);
        return RedisJsonTableWrapper.FromExecuteResult(rawResult, redisCommand.CommandTypeTypeType);
    }

    /// <summary>
    /// Fast-fail Redis executor: bypasses BaseDbFactoryWrapper's 30-second acquisition backoff
    /// so cache/broadcast calls degrade in milliseconds when Dragonfly/Redis is unreachable
    /// and automatically probe recovery once the short cooldown expires.
    /// </summary>
    private async Task<INpOnWrapperResult?> ExecuteRedisFastFailAsync(RedisDbCommand command)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _circuitOpenUntilUtcTicks))
        {
            return RedisDriver.CreateFailureResult(command, EDbError.Connection);
        }

        var factory = Factory;
        if (factory == null)
        {
            return RedisDriver.CreateFailureResult(command, EDbError.Connection);
        }

        NpOnDbConnection? connection = null;
        try
        {
            connection = await factory.GetConnectionAsync().ConfigureAwait(false);
            if (connection == null || !connection.Driver.IsValidSession)
            {
                OpenCircuit();
                return RedisDriver.CreateFailureResult(command, EDbError.Connection);
            }

            INpOnWrapperResult result = await connection.Driver.Execute(command).ConfigureAwait(false);
            if (!result.Status && !connection.Driver.IsValidSession)
            {
                OpenCircuit();
            }
            else
            {
                Interlocked.Exchange(ref _circuitOpenUntilUtcTicks, 0);
            }

            return result;
        }
        catch (Exception ex) when (ex is RedisConnectionException or TimeoutException or ObjectDisposedException)
        {
            OpenCircuit();
            return RedisDriver.CreateFailureResult(command, EDbError.Connection);
        }
        finally
        {
            if (connection != null)
            {
                factory.ReleaseConnection(connection);
            }
        }
    }

    private void OpenCircuit()
    {
        Interlocked.Exchange(ref _circuitOpenUntilUtcTicks, DateTime.UtcNow.Add(OutageCooldown).Ticks);
    }

    // public Redis

    #region Single Operations

    #region Generic Type

    public Task<INpOnWrapperResult?> GetAsBaseResult(string key)
    {
        var command = new RedisDbCommand(key, ERedisCommand.Get);
        return ExecuteRedisFastFailAsync(command);
    }

    public Task<INpOnWrapperResult?> SetAsBaseResult(string key, string value, TimeSpan? expiry = null)
    {
        var command = new RedisDbCommand(key, ERedisCommand.Set, value, expiry ?? TimeSpan.FromMinutes(5));
        return ExecuteRedisFastFailAsync(command);
    }

    public Task<INpOnWrapperResult?> DeleteAsBaseResult(string key)
    {
        var command = new RedisDbCommand(key, ERedisCommand.Delete);
        return ExecuteRedisFastFailAsync(command);
    }

    #endregion Generic Type


    #region Redis Wrapper Type

    public async Task<RedisValueWrapper?> Get(string key)
    {
        var result = await GetAsBaseResult(key);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> Set(string key, string value, TimeSpan? expiry = null)
    {
        var result = await SetAsBaseResult(key, value, expiry ?? TimeSpan.FromMinutes(5));
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> Delete(string key)
    {
        var result = await DeleteAsBaseResult(key);
        return result as RedisValueWrapper;
    }

    #endregion Redis Wrapper Type

    #endregion Single Operations


    #region Bulk Operations

    #region Generic Type

    public Task<INpOnWrapperResult?> GetManyAsBaseResult(params string[] keys)
    {
        var redisKeys = keys.Select(k => (RedisKey)k).ToArray();
        var command = new RedisDbCommand(ERedisCommand.GetMany, redisKeys);
        return ExecuteRedisFastFailAsync(command);
    }

    public Task<INpOnWrapperResult?> SetManyAsBaseResult(
        Dictionary<string, string> keyValues, TimeSpan? expiry = null)
    {
        var pairs = keyValues
            .Select(kvp => new KeyValuePair<RedisKey, RedisValue>(kvp.Key, kvp.Value))
            .ToArray();
        var command = new RedisDbCommand(pairs, expiry ?? TimeSpan.FromMinutes(5));
        return ExecuteRedisFastFailAsync(command);
    }

    public Task<INpOnWrapperResult?> DeleteManyAsBaseResult(params string[] keys)
    {
        var redisKeys = keys.Select(k => (RedisKey)k).ToArray();
        var command = new RedisDbCommand(ERedisCommand.DeleteMany, redisKeys);
        return ExecuteRedisFastFailAsync(command);
    }

    #endregion Generic Type

    #region Redis Wrapper Type

    public async Task<RedisValueWrapper?> GetMany(params string[] keys)
    {
        var redisKeys = keys.Select(k => (RedisKey)k).ToArray();
        var command = new RedisDbCommand(ERedisCommand.GetMany, redisKeys);
        var result = await ExecuteRedisFastFailAsync(command);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> SetMany(Dictionary<string, string> keyValues,
        TimeSpan? expiry = null)
    {
        var pairs = keyValues
            .Select(kvp => new KeyValuePair<RedisKey, RedisValue>(kvp.Key, kvp.Value))
            .ToArray();
        var command = new RedisDbCommand(pairs, expiry ?? TimeSpan.FromMinutes(5));
        var result = await ExecuteRedisFastFailAsync(command);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> DeleteMany(params string[] keys)
    {
        var redisKeys = keys.Select(k => (RedisKey)k).ToArray();
        var command = new RedisDbCommand(ERedisCommand.DeleteMany, redisKeys);
        var result = await ExecuteRedisFastFailAsync(command);
        return result as RedisValueWrapper;
    }

    #endregion Redis Wrapper Type

    #endregion Bulk Operations


    #region Customize

    public async Task<RedisValueWrapper?> CustomizeString(string commandText)
    {
        var result = await ExecuteRedisFastFailAsync(new RedisDbCommand(commandText));
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> CustomizeCommand(INpOnDbCommand command)
    {
        RedisDbCommand redisCommand = command as RedisDbCommand ?? new RedisDbCommand(command.CommandText);
        var result = await ExecuteRedisFastFailAsync(redisCommand);
        return result as RedisValueWrapper;
    }

    public Task<INpOnWrapperResult?> CustomizeStringAsBaseResult(string commandText)
    {
        return ExecuteRedisFastFailAsync(new RedisDbCommand(commandText));
    }

    public Task<INpOnWrapperResult?> CustomizeCommandAsBaseResult(INpOnDbCommand command)
    {
        RedisDbCommand redisCommand = command as RedisDbCommand ?? new RedisDbCommand(command.CommandText);
        return ExecuteRedisFastFailAsync(redisCommand);
    }

    public Task<INpOnWrapperResult?> Publish(string channel)
    {
        RedisDbCommand redisCommand = new RedisDbCommand(channel, message: null);
        return ExecuteRedisFastFailAsync(redisCommand);
    }

    public Task<INpOnWrapperResult?> Subscribe(BaseBroadcastMessage message)
    {
        RedisDbCommand redisCommand = new RedisDbCommand(message);
        return ExecuteRedisFastFailAsync(redisCommand);
    }

    #endregion Customize


    #region Atomic String Operations

    public async Task<RedisValueWrapper?> SetIfNotExistsAsync(string key, string value, TimeSpan? expiry = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        RedisDbCommand command = RedisDbCommand.CreateSetIfNotExists(key, value, expiry);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public Task<RedisValueWrapper?> StringIncrementAsync(string key, long value = 1, TimeSpan? expiry = null)
        => StringIncrementAsync(key, value, expiry, ERedisExpiryMode.WhenNoExpiry);

    public async Task<RedisValueWrapper?> StringIncrementAsync(
        string key,
        long value,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        RedisDbCommand command = RedisDbCommand.CreateStringIncrement(key, value, expiry, expiryMode);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    #endregion Atomic String Operations


    #region Hash Operations

    public async Task<RedisValueWrapper?> HashGetAsync(string key, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);

        RedisDbCommand command = RedisDbCommand.CreateHashGet(key, field);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public Task<RedisValueWrapper?> HashSetEntryAsync(
        string key,
        string field,
        string value,
        TimeSpan? expiry = null)
        => HashSetEntryAsync(key, field, value, expiry, ERedisExpiryMode.Always);

    public async Task<RedisValueWrapper?> HashSetEntryAsync(
        string key,
        string field,
        string value,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(value);

        var command = new RedisDbCommand(key, [new HashEntry(field, value)], expiry).WithExpiryMode(expiryMode);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public Task<RedisValueWrapper?> HashSetAsync(
        string key,
        HashEntry[] entries,
        TimeSpan? expiry = null)
        => HashSetInternalAsync(key, entries, expiry, ERedisExpiryMode.Always);

    public Task<RedisValueWrapper?> HashSetAsync(
        string key,
        IReadOnlyDictionary<string, string> entries,
        TimeSpan? expiry = null,
        ERedisExpiryMode expiryMode = ERedisExpiryMode.Always)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            return Task.FromResult<RedisValueWrapper?>(new RedisValueWrapper(new RedisValueContainer(true)));
        }

        var hashEntries = new HashEntry[entries.Count];
        int index = 0;
        foreach (KeyValuePair<string, string> kvp in entries)
        {
            hashEntries[index++] = new HashEntry(kvp.Key, kvp.Value);
        }

        return HashSetInternalAsync(key, hashEntries, expiry, expiryMode);
    }

    private async Task<RedisValueWrapper?> HashSetInternalAsync(
        string key,
        HashEntry[] entries,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Length == 0)
        {
            return new RedisValueWrapper(new RedisValueContainer(true));
        }

        var command = new RedisDbCommand(key, entries, expiry).WithExpiryMode(expiryMode);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisHashWrapper?> HashGetAllAsync(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var command = new RedisDbCommand(key, ERedisCommand.HashGetAll);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisHashWrapper;
    }

    public async Task<RedisValueWrapper?> HashDeleteAsync(string key, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);

        RedisDbCommand command = RedisDbCommand.CreateHashDelete(key, field);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> HashDeleteAsync(string key, params string[] fields)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(fields);

        if (fields.Length == 0)
        {
            return new RedisValueWrapper(new RedisValueContainer(0L));
        }

        RedisDbCommand command = RedisDbCommand.CreateHashDelete(key, fields);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    #endregion Hash Operations


    #region Set Operations

    public Task<RedisValueWrapper?> SetAddAsync(string key, string member, TimeSpan? expiry = null)
        => SetAddAsync(key, member, expiry, ERedisExpiryMode.Always);

    public async Task<RedisValueWrapper?> SetAddAsync(
        string key,
        string member,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);

        var command = new RedisDbCommand(key, ERedisCommand.SetAdd, (RedisValue)member, expiry)
            .WithExpiryMode(expiryMode);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public Task<RedisValueWrapper?> SetAddAsync(string key, string[] members, TimeSpan? expiry = null)
        => SetAddAsync(key, members, expiry, ERedisExpiryMode.Always);

    public async Task<RedisValueWrapper?> SetAddAsync(
        string key,
        string[] members,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(members);

        if (members.Length == 0)
        {
            return new RedisValueWrapper(new RedisValueContainer(0L));
        }

        var redisValues = new RedisValue[members.Length];
        for (int i = 0; i < members.Length; i++)
            redisValues[i] = members[i];

        var command = new RedisDbCommand(key, ERedisCommand.SetAdd, redisValues)
            .WithExpiry(expiry, expiryMode);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> SetRemoveAsync(string key, string member)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);

        var command = new RedisDbCommand(key, ERedisCommand.SetRemove, (RedisValue)member);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> SetRemoveAsync(string key, string[] members)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(members);

        if (members.Length == 0)
        {
            return new RedisValueWrapper(new RedisValueContainer(0L));
        }

        var redisValues = new RedisValue[members.Length];
        for (int i = 0; i < members.Length; i++)
            redisValues[i] = members[i];

        var command = new RedisDbCommand(key, ERedisCommand.SetRemove, redisValues);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> SetMembersAsync(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var command = new RedisDbCommand(key, ERedisCommand.SetMembers);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    #endregion Set Operations


    #region Sorted Set Operations

    public Task<RedisValueWrapper?> SortedSetAddAsync(
        string key,
        string member,
        double score,
        TimeSpan? expiry = null)
        => SortedSetAddAsync(key, member, score, expiry, ERedisExpiryMode.Always);

    public async Task<RedisValueWrapper?> SortedSetAddAsync(
        string key,
        string member,
        double score,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);

        RedisDbCommand command = RedisDbCommand.CreateSortedSetAdd(key, member, score, expiry)
            .WithExpiryMode(expiryMode);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string member)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);

        RedisDbCommand command = RedisDbCommand.CreateSortedSetRemove(key, member);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string[] members)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(members);

        if (members.Length == 0)
        {
            return new RedisValueWrapper(new RedisValueContainer(0L));
        }

        RedisDbCommand command = RedisDbCommand.CreateSortedSetRemove(key, members);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public async Task<RedisValueWrapper?> SortedSetRangeByScoreAsync(
        string key,
        double minScore = double.NegativeInfinity,
        double maxScore = double.PositiveInfinity,
        Exclude exclude = Exclude.None,
        Order order = Order.Ascending,
        long skip = 0,
        long take = -1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        RedisDbCommand command = RedisDbCommand.CreateSortedSetRangeByScore(
            key, minScore, maxScore, exclude, order, skip, take);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public Task<RedisValueWrapper?> SortedSetRangeByScoreAsync(
        string key,
        double minScore,
        double maxScore,
        ERedisScoreExclude exclude,
        ERedisSortOrder order = ERedisSortOrder.Ascending,
        long skip = 0,
        long take = -1)
        => SortedSetRangeByScoreAsync(
            key,
            minScore,
            maxScore,
            exclude.ToStackExchangeExclude(),
            order.ToStackExchangeOrder(),
            skip,
            take);

    public async Task<RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(
        string key,
        double minScore = double.NegativeInfinity,
        double maxScore = double.PositiveInfinity,
        Exclude exclude = Exclude.None)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        RedisDbCommand command = RedisDbCommand.CreateSortedSetRemoveRangeByScore(
            key, minScore, maxScore, exclude);
        var result = await ExecuteRedisFastFailAsync(command).ConfigureAwait(false);
        return result as RedisValueWrapper;
    }

    public Task<RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(
        string key,
        double minScore,
        double maxScore,
        ERedisScoreExclude exclude)
        => SortedSetRemoveRangeByScoreAsync(key, minScore, maxScore, exclude.ToStackExchangeExclude());

    #endregion Sorted Set Operations
}