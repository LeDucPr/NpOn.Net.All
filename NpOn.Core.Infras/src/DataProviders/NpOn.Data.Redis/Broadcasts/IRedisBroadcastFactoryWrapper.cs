using Common.Extensions.NpOn.BaseDbFactory.Broadcasts;
using Common.Extensions.NpOn.BaseDbFactory.FactoryResults;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbResults;

namespace NpOn.Data.Redis.Broadcasts;

public  interface IRedisBroadcastFactoryWrapper : IBaseBroadcastFactoryWrapper
{
    IDbDriverFactory? Factory { get; set; }
    EDb DbType { get; set; }
    Task<INpOnWrapperResult?> PublishAsync(BaseBroadcastMessage message);
}