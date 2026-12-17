using Common.Extensions.NpOn.BaseDbFactory.Broadcasts;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.NpOn.RedisExtCm.Results;
using StackExchange.Redis;

namespace Common.Infrastructures.DbFactories.NpOn.RedisFactory;

public interface IRedisFactoryWrapper : IDbFactoryWrapper
{
    #region Single Operations

    Task<INpOnWrapperResult?> GetAsBaseResult(string key);
    Task<INpOnWrapperResult?> SetAsBaseResult(string key, string value, TimeSpan? expiry = null);
    Task<INpOnWrapperResult?> DeleteAsBaseResult(string key);
    Task<RedisValueWrapper?> Get(string key);
    Task<RedisValueWrapper?> Set(string key, string value, TimeSpan? expiry = null);
    Task<RedisValueWrapper?> Delete(string key);

    #endregion Single Operations


    #region Bulk Operations

    Task<INpOnWrapperResult?> GetManyAsBaseResult(params string[] keys);
    Task<INpOnWrapperResult?> SetManyAsBaseResult(Dictionary<string, string> keyValues, TimeSpan? expiry = null);
    Task<INpOnWrapperResult?> DeleteManyAsBaseResult(params string[] keys);
    Task<RedisValueWrapper?> GetMany(params string[] keys);
    Task<RedisValueWrapper?> SetMany(Dictionary<string, string> keyValues, TimeSpan? expiry = null);
    Task<RedisValueWrapper?> DeleteMany(params string[] keys);

    #endregion Bulk Operations


    #region Customize

    Task<RedisValueWrapper?> CustomizeString(string commandText);
    Task<RedisValueWrapper?> CustomizeCommand(INpOnDbCommand command);
    Task<INpOnWrapperResult?> CustomizeStringAsBaseResult(string commandText);
    Task<INpOnWrapperResult?> CustomizeCommandAsBaseResult(INpOnDbCommand command);
    Task<INpOnWrapperResult?> Publish(string channel);
    Task<INpOnWrapperResult?> Subscribe(BaseBroadcastMessage message);

    #endregion Customize


    #region Atomic String Operations

    Task<RedisValueWrapper?> SetIfNotExistsAsync(string key, string value, TimeSpan? expiry = null);
    Task<RedisValueWrapper?> StringIncrementAsync(string key, long value = 1, TimeSpan? expiry = null);

    #endregion Atomic String Operations


    #region Hash Operations

    Task<RedisValueWrapper?> HashGetAsync(string key, string field);
    Task<RedisValueWrapper?> HashSetEntryAsync(string key, string field, string value, TimeSpan? expiry = null);
    Task<RedisValueWrapper?> HashSetAsync(string key, HashEntry[] entries, TimeSpan? expiry = null);
    Task<RedisHashWrapper?> HashGetAllAsync(string key);
    Task<RedisValueWrapper?> HashDeleteAsync(string key, string field);
    Task<RedisValueWrapper?> HashDeleteAsync(string key, params string[] fields);

    #endregion Hash Operations


    #region Set Operations

    Task<RedisValueWrapper?> SetAddAsync(string key, string member, TimeSpan? expiry = null);
    Task<RedisValueWrapper?> SetAddAsync(string key, string[] members, TimeSpan? expiry = null);
    Task<RedisValueWrapper?> SetRemoveAsync(string key, string member);
    Task<RedisValueWrapper?> SetRemoveAsync(string key, string[] members);
    Task<RedisValueWrapper?> SetMembersAsync(string key);

    #endregion Set Operations


    #region Sorted Set Operations

    Task<RedisValueWrapper?> SortedSetAddAsync(string key, string member, double score, TimeSpan? expiry = null);
    Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string member);
    Task<RedisValueWrapper?> SortedSetRemoveAsync(string key, string[] members);
    Task<RedisValueWrapper?> SortedSetRangeByScoreAsync(
        string key,
        double minScore = double.NegativeInfinity,
        double maxScore = double.PositiveInfinity,
        Exclude exclude = Exclude.None,
        Order order = Order.Ascending,
        long skip = 0,
        long take = -1);
    Task<RedisValueWrapper?> SortedSetRemoveRangeByScoreAsync(
        string key,
        double minScore = double.NegativeInfinity,
        double maxScore = double.PositiveInfinity,
        Exclude exclude = Exclude.None);

    #endregion Sorted Set Operations
}