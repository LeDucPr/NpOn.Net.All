using Common.Infrastructures.NpOn.RedisExtCm.Commands;
using Common.Infrastructures.NpOn.RedisExtCm.Results;
using StackExchange.Redis;

namespace Common.Infrastructures.DbFactories.NpOn.RedisFactory;

/// <summary>
/// Atomic string, hash, set, and sorted-set Redis primitives.
/// Every member carries a Default Interface Method (DIM) to preserve 3.0.x SemVer source and binary
/// compatibility for external <see cref="IRedisFactoryWrapper"/> implementations and test mocks.
/// </summary>
public interface IRedisAtomicOperations
{
    #region Atomic String Operations

    /// <summary>Atomically sets <paramref name="key"/> only when it does not already exist (<c>SET ... NX</c>).</summary>
    Task<RedisValueWrapper?> SetIfNotExistsAsync(string key, string value, TimeSpan? expiry = null)
        => throw CreateNotSupported(nameof(SetIfNotExistsAsync));

    /// <summary>
    /// Atomically increments <paramref name="key"/> by <paramref name="value"/>.
    /// When <paramref name="expiry"/> is provided, applies fixed-window (<see cref="ERedisExpiryMode.WhenNoExpiry"/>)
    /// expiration inside a single atomic Lua script.
    /// </summary>
    Task<RedisValueWrapper?> StringIncrementAsync(string key, long value = 1, TimeSpan? expiry = null)
        => throw CreateNotSupported(nameof(StringIncrementAsync));

    /// <summary>
    /// Atomically increments <paramref name="key"/> by <paramref name="value"/> with explicit expiry semantics.
    /// </summary>
    Task<RedisValueWrapper?> StringIncrementAsync(
        string key,
        long value,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
        => expiryMode == ERedisExpiryMode.WhenNoExpiry
            ? StringIncrementAsync(key, value, expiry)
            : throw CreateNotSupported(nameof(StringIncrementAsync));

    #endregion Atomic String Operations


    #region Hash Operations

    /// <summary>Gets a single field value from a Redis hash (<c>HGET</c>).</summary>
    Task<RedisValueWrapper?> HashGetAsync(string key, string field)
        => throw CreateNotSupported(nameof(HashGetAsync));

    /// <summary>Sets a single field in a Redis hash, atomically applying <paramref name="expiry"/> when specified.</summary>
    Task<RedisValueWrapper?> HashSetEntryAsync(string key, string field, string value, TimeSpan? expiry = null)
        => throw CreateNotSupported(nameof(HashSetEntryAsync));

    /// <summary>Sets a single field in a Redis hash with explicit atomic expiry semantics.</summary>
    Task<RedisValueWrapper?> HashSetEntryAsync(
        string key,
        string field,
        string value,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
        => expiryMode == ERedisExpiryMode.Always
            ? HashSetEntryAsync(key, field, value, expiry)
            : throw CreateNotSupported(nameof(HashSetEntryAsync));

    /// <summary>Sets multiple fields in a Redis hash, atomically applying <paramref name="expiry"/> when specified.</summary>
    Task<RedisValueWrapper?> HashSetAsync(string key, HashEntry[] entries, TimeSpan? expiry = null)
        => throw CreateNotSupported(nameof(HashSetAsync));

    /// <summary>
    /// Provider-neutral overload that sets multiple fields in a Redis hash without requiring <see cref="HashEntry"/>.
    /// </summary>
    Task<RedisValueWrapper?> HashSetAsync(
        string key,
        IReadOnlyDictionary<string, string> entries,
        TimeSpan? expiry = null,
        ERedisExpiryMode expiryMode = ERedisExpiryMode.Always)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (expiryMode != ERedisExpiryMode.Always)
            throw CreateNotSupported(nameof(HashSetAsync));

        var hashEntries = new HashEntry[entries.Count];
        int index = 0;
        foreach (KeyValuePair<string, string> kvp in entries)
        {
            hashEntries[index++] = new HashEntry(kvp.Key, kvp.Value);
        }

        return HashSetAsync(key, hashEntries, expiry);
    }

    /// <summary>Gets all field-value entries of a Redis hash (<c>HGETALL</c>).</summary>
    Task<RedisHashWrapper?> HashGetAllAsync(string key)
        => throw CreateNotSupported(nameof(HashGetAllAsync));

    /// <summary>Deletes a single field from a Redis hash (<c>HDEL</c>).</summary>
    Task<RedisValueWrapper?> HashDeleteAsync(string key, string field)
        => throw CreateNotSupported(nameof(HashDeleteAsync));

    /// <summary>Deletes multiple fields from a Redis hash (<c>HDEL</c>).</summary>
    Task<RedisValueWrapper?> HashDeleteAsync(string key, params string[] fields)
        => throw CreateNotSupported(nameof(HashDeleteAsync));

    #endregion Hash Operations


    #region Set Operations

    /// <summary>Adds a member to a Redis set, atomically applying <paramref name="expiry"/> when specified.</summary>
    Task<RedisValueWrapper?> SetAddAsync(string key, string member, TimeSpan? expiry = null)
        => throw CreateNotSupported(nameof(SetAddAsync));

    /// <summary>Adds a member to a Redis set with explicit atomic expiry semantics.</summary>
    Task<RedisValueWrapper?> SetAddAsync(string key, string member, TimeSpan? expiry, ERedisExpiryMode expiryMode)
        => expiryMode == ERedisExpiryMode.Always
            ? SetAddAsync(key, member, expiry)
            : throw CreateNotSupported(nameof(SetAddAsync));

    /// <summary>Adds multiple members to a Redis set, atomically applying <paramref name="expiry"/> when specified.</summary>
    Task<RedisValueWrapper?> SetAddAsync(string key, string[] members, TimeSpan? expiry = null)
        => throw CreateNotSupported(nameof(SetAddAsync));

    /// <summary>Adds multiple members to a Redis set with explicit atomic expiry semantics.</summary>
    Task<RedisValueWrapper?> SetAddAsync(string key, string[] members, TimeSpan? expiry, ERedisExpiryMode expiryMode)
        => expiryMode == ERedisExpiryMode.Always
            ? SetAddAsync(key, members, expiry)
            : throw CreateNotSupported(nameof(SetAddAsync));

    /// <summary>Removes a member from a Redis set (<c>SREM</c>).</summary>
    Task<RedisValueWrapper?> SetRemoveAsync(string key, string member)
        => throw CreateNotSupported(nameof(SetRemoveAsync));

    /// <summary>Removes multiple members from a Redis set (<c>SREM</c>).</summary>
    Task<RedisValueWrapper?> SetRemoveAsync(string key, string[] members)
        => throw CreateNotSupported(nameof(SetRemoveAsync));

    /// <summary>Returns all members of a Redis set (<c>SMEMBERS</c>).</summary>
    Task<RedisValueWrapper?> SetMembersAsync(string key)
        => throw CreateNotSupported(nameof(SetMembersAsync));

    #endregion Set Operations


    #region Sorted Set Operations

    /// <summary>Adds or updates a scored member in a Redis sorted set, atomically applying <paramref name="expiry"/> when specified.</summary>
    Task<RedisValueWrapper?> SortedSetAddAsync(string key, string member, double score, TimeSpan? expiry = null)
        => throw CreateNotSupported(nameof(SortedSetAddAsync));

    /// <summary>Adds or updates a scored member in a Redis sorted set with explicit atomic expiry semantics.</summary>
    Task<RedisValueWrapper?> SortedSetAddAsync(
        string key,
        string member,
        double score,
        TimeSpan? expiry,
        ERedisExpiryMode expiryMode)
        => expiryMode == ERedisExpiryMode.Always
            ? SortedSetAddAsync(key, member, score, expiry)
            : throw CreateNotSupported(nameof(SortedSetAddAsync));

    /// <summary>Removes a member from a Redis sorted set (<c>ZREM</c>).</summary>
    Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string member)
        => throw CreateNotSupported(nameof(SortedSetRemoveAsync));

    /// <summary>Removes multiple members from a Redis sorted set (<c>ZREM</c>).</summary>
    Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string[] members)
        => throw CreateNotSupported(nameof(SortedSetRemoveAsync));

    /// <summary>Queries sorted-set members by score range (<c>ZRANGEBYSCORE</c>).</summary>
    Task<RedisValueWrapper?> SortedSetRangeByScoreAsync(
        string key,
        double minScore = double.NegativeInfinity,
        double maxScore = double.PositiveInfinity,
        Exclude exclude = Exclude.None,
        Order order = Order.Ascending,
        long skip = 0,
        long take = -1)
        => throw CreateNotSupported(nameof(SortedSetRangeByScoreAsync));

    /// <summary>Provider-neutral overload for <c>ZRANGEBYSCORE</c> using NpOn-typed enums.</summary>
    Task<RedisValueWrapper?> SortedSetRangeByScoreAsync(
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

    /// <summary>Removes sorted-set members within a score range (<c>ZREMRANGEBYSCORE</c>).</summary>
    Task<RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(
        string key,
        double minScore = double.NegativeInfinity,
        double maxScore = double.PositiveInfinity,
        Exclude exclude = Exclude.None)
        => throw CreateNotSupported(nameof(SortedSetRemoveRangeByScoreAsync));

    /// <summary>Provider-neutral overload for <c>ZREMRANGEBYSCORE</c> using NpOn-typed enums.</summary>
    Task<RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(
        string key,
        double minScore,
        double maxScore,
        ERedisScoreExclude exclude)
        => SortedSetRemoveRangeByScoreAsync(key, minScore, maxScore, exclude.ToStackExchangeExclude());

    #endregion Sorted Set Operations

    private NotSupportedException CreateNotSupported(string operationName)
        => new($"{GetType().Name} does not implement {nameof(IRedisAtomicOperations)}.{operationName}.");
}
