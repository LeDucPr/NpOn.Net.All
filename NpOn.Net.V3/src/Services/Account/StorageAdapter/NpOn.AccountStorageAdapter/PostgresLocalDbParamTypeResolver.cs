using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using NpOn.LocalQueryCatalog;
using NpgsqlTypes;

namespace MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;

/// <summary>
/// Maps SQLite catalog <c>field_type</c> metadata into strongly-typed <see cref="NpOnDbCommandParam{NpgsqlDbType}"/>.
/// </summary>
public sealed class PostgresLocalDbParamTypeResolver : ILocalDbParamTypeResolver
{
    public EDb DbType => EDb.Postgres;

    public INpOnDbCommandParam CreateParameter(
        string name,
        object? value,
        int fieldType,
        string? fieldTypeString)
    {
        NpgsqlDbType pgType = (NpgsqlDbType)fieldType;
        return new NpOnDbCommandParam<NpgsqlDbType>(name, value, pgType);
    }
}
