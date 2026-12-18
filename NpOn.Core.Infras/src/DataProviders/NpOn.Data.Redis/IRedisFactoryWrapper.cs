using Common.Extensions.NpOn.BaseDbFactory.Broadcasts;
using Common.Extensions.NpOn.BaseDbFactory.Generics;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Infrastructures.NpOn.RedisExtCm.Results;

namespace Common.Infrastructures.DbFactories.NpOn.RedisFactory;

/// <summary>
/// High-level Redis UDAL factory wrapper contract.
/// Inherits <see cref="IRedisAtomicOperations"/> (all Default Interface Methods) so 3.0.x external
/// implementers and test mocks remain source- and binary-compatible while full implementations
/// such as <see cref="RedisFactoryWrapper"/> expose atomic Lua-backed primitives.
/// </summary>
public interface IRedisFactoryWrapper : IDbFactoryWrapper, IRedisAtomicOperations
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
}
