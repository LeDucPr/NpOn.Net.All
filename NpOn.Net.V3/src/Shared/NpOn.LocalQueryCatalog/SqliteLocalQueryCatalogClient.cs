using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using Common.Extensions.NpOn.CommonDb.DbCommands;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbCommands;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace NpOn.LocalQueryCatalog;

/// <summary>
/// SQLite-backed <see cref="ILocalQueryCatalogClient"/> that seeds if missing,
/// opens existing catalogs in <see cref="SqliteOpenMode.ReadOnly"/> when configured,
/// and caches all compiled templates in an immutable <see cref="FrozenDictionary{TKey, TValue}"/>.
/// </summary>
public sealed class SqliteLocalQueryCatalogClient : ILocalQueryCatalogClient
{
    private readonly FrozenDictionary<CatalogKey, CompiledLocalQueryTemplate> _templates;
    private readonly FrozenDictionary<EDb, ILocalDbParamTypeResolver> _resolvers;
    private readonly ILogger<SqliteLocalQueryCatalogClient> _logger;

    public SqliteLocalQueryCatalogClient(
        IOptions<LocalQueryCatalogOptions> options,
        IEnumerable<ILocalDbParamTypeResolver> paramResolvers,
        ILogger<SqliteLocalQueryCatalogClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(paramResolvers);

        _logger = logger ?? NullLogger<SqliteLocalQueryCatalogClient>.Instance;
        _resolvers = BuildResolverMap(paramResolvers);
        _templates = InitializeAndLoadTemplates(options.Value);
    }

    public int Count => _templates.Count;

    public ValueTask<NpOnDbExecuteCommand?> GetExecCommandAsync(
        string code,
        EDb dbType,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(code) || dbType == EDb.Unknown)
        {
            return ValueTask.FromResult<NpOnDbExecuteCommand?>(null);
        }

        if (!_templates.TryGetValue(new CatalogKey(code, dbType), out CompiledLocalQueryTemplate? template))
        {
            return ValueTask.FromResult<NpOnDbExecuteCommand?>(null);
        }

        return ValueTask.FromResult<NpOnDbExecuteCommand?>(BuildCommandFromTemplate(template));
    }

    public ValueTask<LocalQueryCatalogEntry?> GetEntryAsync(
        string code,
        EDb dbType,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(code) || dbType == EDb.Unknown)
        {
            return ValueTask.FromResult<LocalQueryCatalogEntry?>(null);
        }

        return _templates.TryGetValue(new CatalogKey(code, dbType), out CompiledLocalQueryTemplate? template)
            ? ValueTask.FromResult<LocalQueryCatalogEntry?>(template.Entry)
            : ValueTask.FromResult<LocalQueryCatalogEntry?>(null);
    }

    public static string ResolvePathRelativeToBase(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    }

    public static void SeedCatalogDatabase(string resolvedDbPath, string? resolvedSeedSqlPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedDbPath);

        string? directory = Path.GetDirectoryName(resolvedDbPath);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = resolvedDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        using var connection = new SqliteConnection(connBuilder.ConnectionString);
        connection.Open();

        using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = DELETE;";
            pragmaCmd.ExecuteNonQuery();
        }

        using var tx = connection.BeginTransaction();
        using (var schemaCmd = connection.CreateCommand())
        {
            schemaCmd.Transaction = tx;
            schemaCmd.CommandText = LocalQueryCatalogSchema.CreateTablesSql;
            schemaCmd.ExecuteNonQuery();
        }

        string seedSha256 = string.Empty;
        if (!string.IsNullOrWhiteSpace(resolvedSeedSqlPath))
        {
            if (!File.Exists(resolvedSeedSqlPath))
            {
                throw new FileNotFoundException(
                    $"LocalQueryCatalog seed SQL file was not found at '{resolvedSeedSqlPath}'.",
                    resolvedSeedSqlPath);
            }

            byte[] seedBytes = File.ReadAllBytes(resolvedSeedSqlPath);
            seedSha256 = Convert.ToHexStringLower(SHA256.HashData(seedBytes));

            string seedSql = System.Text.Encoding.UTF8.GetString(seedBytes);
            if (!string.IsNullOrWhiteSpace(seedSql))
            {
                using var seedCmd = connection.CreateCommand();
                seedCmd.Transaction = tx;
                seedCmd.CommandText = seedSql;
                seedCmd.ExecuteNonQuery();
            }
        }

        using (var metaCmd = connection.CreateCommand())
        {
            metaCmd.Transaction = tx;
            metaCmd.CommandText = """
                INSERT OR REPLACE INTO catalog_metadata (schema_version, seed_sha256, built_utc)
                VALUES ('1', @seed_sha256, @built_utc);
                """;
            metaCmd.Parameters.AddWithValue("@seed_sha256", seedSha256);
            metaCmd.Parameters.AddWithValue("@built_utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            metaCmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private NpOnDbExecuteCommand BuildCommandFromTemplate(CompiledLocalQueryTemplate template)
    {
        LocalQueryParamEntry[] paramDefs = template.Parameters;
        INpOnDbCommandParam[] parameters;

        if (paramDefs.Length == 0)
        {
            parameters = Array.Empty<INpOnDbCommandParam>();
        }
        else
        {
            // Allocate exact-sized array (NEVER ArrayPool.Shared.Rent, which leaves trailing null slots).
            parameters = new INpOnDbCommandParam[paramDefs.Length];
            _resolvers.TryGetValue(template.DbType, out ILocalDbParamTypeResolver? resolver);

            for (int i = 0; i < paramDefs.Length; i++)
            {
                LocalQueryParamEntry def = paramDefs[i];
                parameters[i] = resolver is not null
                    ? resolver.CreateParameter(def.FieldName, null, def.FieldType, def.FieldTypeString)
                    : new NpOnDbCommandParam(def.FieldName, null, def.FieldType);
            }
        }

        return new NpOnDbExecuteCommand
        {
            CommandText = template.CommandText,
            ExecType = template.ExecType,
            AccessMode = template.AccessMode,
            Parameters = parameters
        };
    }

    private FrozenDictionary<CatalogKey, CompiledLocalQueryTemplate> InitializeAndLoadTemplates(
        LocalQueryCatalogOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.CatalogDbPath))
        {
            throw new InvalidOperationException("LocalQueryCatalog:CatalogDbPath must be configured.");
        }

        string resolvedDbPath = ResolvePathRelativeToBase(options.CatalogDbPath);
        string? resolvedSeedPath = string.IsNullOrWhiteSpace(options.SeedSqlPath)
            ? null
            : ResolvePathRelativeToBase(options.SeedSqlPath);

        if (!File.Exists(resolvedDbPath))
        {
            if (!options.AutoSeedIfMissing)
            {
                throw new FileNotFoundException(
                    $"LocalQueryCatalog SQLite database '{resolvedDbPath}' does not exist and AutoSeedIfMissing is false.",
                    resolvedDbPath);
            }

            _logger.LogInformation(
                "Seeding missing LocalQueryCatalog database at '{DbPath}' from '{SeedPath}'.",
                resolvedDbPath,
                resolvedSeedPath ?? "<schema-only>");
            SeedCatalogDatabase(resolvedDbPath, resolvedSeedPath);
        }

        SqliteOpenMode openMode = options.ReadOnlyAfterSeed
            ? SqliteOpenMode.ReadOnly
            : SqliteOpenMode.ReadWrite;

        var connBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = resolvedDbPath,
            Mode = openMode,
            Pooling = false
        };

        using var connection = new SqliteConnection(connBuilder.ConnectionString);
        connection.Open();

        var paramsByCatalogId = LoadParameters(connection);
        var entries = LoadCatalogEntries(connection, paramsByCatalogId);

        var dict = new Dictionary<CatalogKey, CompiledLocalQueryTemplate>(entries.Count);
        foreach (LocalQueryCatalogEntry entry in entries)
        {
            string commandText = entry.ExecType == EExecType.ExecFunc && string.IsNullOrWhiteSpace(entry.Query)
                ? entry.ExecFunc ?? string.Empty
                : entry.Query;

            LocalQueryParamEntry[] orderedParams = entry.Parameters.Count == 0
                ? []
                : entry.Parameters.ToArray();

            var compiled = new CompiledLocalQueryTemplate
            {
                Entry = entry,
                CommandText = commandText,
                ExecType = entry.ExecType,
                AccessMode = entry.AccessMode,
                DbType = entry.DbType,
                Parameters = orderedParams
            };

            dict[new CatalogKey(entry.Code, entry.DbType)] = compiled;
        }

        _logger.LogInformation(
            "Loaded {Count} compiled query templates for service '{ServiceName}' from '{DbPath}' (Mode={OpenMode}).",
            dict.Count,
            options.ServiceName,
            resolvedDbPath,
            openMode);

        return dict.ToFrozenDictionary();
    }

    private static Dictionary<string, List<LocalQueryParamEntry>> LoadParameters(SqliteConnection connection)
    {
        var result = new Dictionary<string, List<LocalQueryParamEntry>>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, catalog_id, field_name, field_type, field_type_string, order_sort
            FROM local_query_param
            ORDER BY catalog_id, order_sort ASC;
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string catalogId = reader.GetString(1);
            var param = new LocalQueryParamEntry
            {
                Id = reader.GetString(0),
                CatalogId = catalogId,
                FieldName = reader.GetString(2),
                FieldType = reader.GetInt32(3),
                FieldTypeString = reader.IsDBNull(4) ? null : reader.GetString(4),
                OrderSort = reader.GetInt32(5)
            };

            if (!result.TryGetValue(catalogId, out var list))
            {
                list = [];
                result[catalogId] = list;
            }

            list.Add(param);
        }

        return result;
    }

    private static List<LocalQueryCatalogEntry> LoadCatalogEntries(
        SqliteConnection connection,
        Dictionary<string, List<LocalQueryParamEntry>> paramsByCatalogId)
    {
        var entries = new List<LocalQueryCatalogEntry>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, code, description, exec_func, query, exec_type, service_name, db_type, access_mode
            FROM local_query_catalog
            ORDER BY code, db_type;
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string id = reader.GetString(0);
            paramsByCatalogId.TryGetValue(id, out var parameters);

            entries.Add(new LocalQueryCatalogEntry
            {
                Id = id,
                Code = reader.GetString(1),
                Description = reader.IsDBNull(2) ? null : reader.GetString(2),
                ExecFunc = reader.IsDBNull(3) ? null : reader.GetString(3),
                Query = reader.GetString(4),
                ExecType = (EExecType)reader.GetInt32(5),
                ServiceName = reader.GetString(6),
                DbType = (EDb)reader.GetInt32(7),
                AccessMode = (EQueryAccessMode)reader.GetInt32(8),
                Parameters = parameters is null
                    ? Array.Empty<LocalQueryParamEntry>()
                    : parameters.ToArray()
            });
        }

        return entries;
    }

    private static FrozenDictionary<EDb, ILocalDbParamTypeResolver> BuildResolverMap(
        IEnumerable<ILocalDbParamTypeResolver> resolvers)
    {
        var map = new Dictionary<EDb, ILocalDbParamTypeResolver>();
        foreach (ILocalDbParamTypeResolver resolver in resolvers)
        {
            map[resolver.DbType] = resolver;
        }

        return map.ToFrozenDictionary();
    }

    private readonly record struct CatalogKey : IEquatable<CatalogKey>
    {
        public string Code { get; }
        public EDb DbType { get; }

        public CatalogKey(string code, EDb dbType)
        {
            Code = code;
            DbType = dbType;
        }

        public bool Equals(CatalogKey other) =>
            DbType == other.DbType &&
            string.Equals(Code, other.Code, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Code), (int)DbType);
    }
}
