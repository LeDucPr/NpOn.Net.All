using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbCommands;

namespace NpOn.LocalQueryCatalog;

/// <summary>
/// Resolves provider-specific strongly-typed <see cref="INpOnDbCommandParam"/> instances
/// (for example <c>NpgsqlDbType</c> or <c>EClickHouseDbType</c>) without coupling
/// <c>NpOn.LocalQueryCatalog</c> to any database SDK.
/// </summary>
public interface ILocalDbParamTypeResolver
{
    EDb DbType { get; }

    INpOnDbCommandParam CreateParameter(
        string name,
        object? value,
        int fieldType,
        string? fieldTypeString);
}

/// <summary>
/// In-process L1-cached query catalog client backed by a service-owned SQLite <c>.db</c> file.
/// </summary>
public interface ILocalQueryCatalogClient
{
    ValueTask<NpOnDbExecuteCommand?> GetExecCommandAsync(
        string code,
        EDb dbType,
        CancellationToken cancellationToken = default);

    ValueTask<LocalQueryCatalogEntry?> GetEntryAsync(
        string code,
        EDb dbType,
        CancellationToken cancellationToken = default);

    int Count { get; }
}

/// <summary>
/// Parameter metadata row from <c>local_query_param</c>.
/// </summary>
public sealed record LocalQueryParamEntry
{
    public LocalQueryParamEntry()
    {
    }

    public string Id { get; set; } = string.Empty;
    public string CatalogId { get; set; } = string.Empty;
    public string FieldName { get; set; } = string.Empty;
    public int FieldType { get; set; }
    public string? FieldTypeString { get; set; }
    public int OrderSort { get; set; }
}

/// <summary>
/// Query definition row from <c>local_query_catalog</c> paired with ordered parameters.
/// </summary>
public sealed record LocalQueryCatalogEntry
{
    public LocalQueryCatalogEntry()
    {
    }

    public string Id { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? ExecFunc { get; set; }
    public string Query { get; set; } = string.Empty;
    public EExecType ExecType { get; set; } = EExecType.Query;
    public string ServiceName { get; set; } = string.Empty;
    public EDb DbType { get; set; }
    public EQueryAccessMode AccessMode { get; set; } = EQueryAccessMode.Unspecified;
    public IReadOnlyList<LocalQueryParamEntry> Parameters { get; set; } = [];
}

/// <summary>
/// Pre-compiled immutable template stored in the L1 <see cref="System.Collections.Frozen.FrozenDictionary{TKey, TValue}"/>.
/// </summary>
public sealed record CompiledLocalQueryTemplate
{
    public CompiledLocalQueryTemplate()
    {
    }

    public required LocalQueryCatalogEntry Entry { get; set; }
    public required string CommandText { get; set; }
    public EExecType ExecType { get; set; }
    public EQueryAccessMode AccessMode { get; set; }
    public EDb DbType { get; set; }
    public LocalQueryParamEntry[] Parameters { get; set; } = [];
}

/// <summary>
/// Canonical SQLite schema DDL for per-service local query catalogs.
/// </summary>
public static class LocalQueryCatalogSchema
{
    public const string CreateTablesSql = """
        CREATE TABLE IF NOT EXISTS local_query_catalog (
            id           TEXT PRIMARY KEY,
            code         TEXT NOT NULL,
            description  TEXT,
            exec_func    TEXT,
            query        TEXT NOT NULL,
            exec_type    INTEGER NOT NULL,
            service_name TEXT NOT NULL,
            db_type      INTEGER NOT NULL,
            access_mode  INTEGER NOT NULL,
            UNIQUE(code, db_type)
        );
        CREATE TABLE IF NOT EXISTS local_query_param (
            id                TEXT PRIMARY KEY,
            catalog_id        TEXT NOT NULL,
            field_name        TEXT NOT NULL,
            field_type        INTEGER NOT NULL,
            field_type_string TEXT,
            order_sort        INTEGER NOT NULL DEFAULT 0,
            FOREIGN KEY(catalog_id) REFERENCES local_query_catalog(id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS catalog_metadata (
            schema_version TEXT PRIMARY KEY,
            seed_sha256    TEXT NOT NULL,
            built_utc      TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_lqc_code_db ON local_query_catalog(code, db_type);
        CREATE INDEX IF NOT EXISTS idx_lqp_catalog_order ON local_query_param(catalog_id, order_sort);
        """;
}
