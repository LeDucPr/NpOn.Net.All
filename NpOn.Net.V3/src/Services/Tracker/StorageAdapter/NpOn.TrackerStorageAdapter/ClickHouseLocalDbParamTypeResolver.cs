using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using NpOn.LocalQueryCatalog;

namespace MicroServices.Tracker.StorageAdapter.NpOn.TrackerStorageAdapter;

/// <summary>
/// Maps SQLite catalog <c>field_type</c> metadata into strongly-typed <see cref="NpOnDbCommandParam{EClickHouseDbType}"/>.
/// </summary>
public sealed class ClickHouseLocalDbParamTypeResolver : ILocalDbParamTypeResolver
{
    public EDb DbType => EDb.ClickHouse;

    public INpOnDbCommandParam CreateParameter(
        string name,
        object? value,
        int fieldType,
        string? fieldTypeString)
    {
        EClickHouseDbType clickHouseType = (EClickHouseDbType)fieldType;
        return new NpOnDbCommandParam<EClickHouseDbType>(name, value, clickHouseType);
    }
}
