using Common.Extensions.NpOn.Saga.Ports;

namespace Common.Extensions.NpOn.Saga;

/// <summary>
/// Provides cross-platform access to the PostgreSQL Saga core migration SQL (<c>V001__saga_core.sql</c>),
/// preferring the packaged content file on disk and falling back to the assembly's embedded resource
/// so consumers that exclude NuGet <c>contentFiles</c> can still bootstrap the schema reliably.
/// </summary>
public static class PostgresSagaMigrations
{
    public const string CoreMigrationRelativePath = "Migrations/V001__saga_core.sql";
    public const string CoreMigrationResourceName = "NpOn.Saga.Postgres.Migrations.V001__saga_core.sql";

    /// <summary>
    /// Reads <c>V001__saga_core.sql</c> from <paramref name="baseDirectory"/> (defaults to
    /// <see cref="AppContext.BaseDirectory"/>) when present, falling back to the embedded resource.
    /// </summary>
    public static string ReadCoreMigrationSql(string? baseDirectory = null)
    {
        string root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        string diskPath = Path.Combine(root, "Migrations", "V001__saga_core.sql");
        if (File.Exists(diskPath))
        {
            return File.ReadAllText(diskPath);
        }

        return ReadEmbeddedCoreMigrationSql();
    }

    /// <summary>
    /// Reads <c>V001__saga_core.sql</c> directly from the <c>NpOn.Saga.Postgres</c> embedded resource stream.
    /// </summary>
    public static string ReadEmbeddedCoreMigrationSql()
    {
        using Stream? stream = typeof(PostgresSagaMigrations).Assembly
            .GetManifestResourceStream(CoreMigrationResourceName);

        if (stream is null)
        {
            throw new InvalidOperationException(
                $"Embedded PostgreSQL Saga migration resource '{CoreMigrationResourceName}' was not found.");
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
