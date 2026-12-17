using System.ComponentModel.DataAnnotations;

namespace NpOn.LocalQueryCatalog;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration for per-service embedded SQLite query catalogs.
/// </summary>
public sealed record LocalQueryCatalogOptions
{
    public const string SectionName = "LocalQueryCatalog";

    public LocalQueryCatalogOptions()
    {
    }

    [Required]
    public string CatalogDbPath { get; set; } = string.Empty;

    public string? SeedSqlPath { get; set; }

    public bool AutoSeedIfMissing { get; set; } = true;

    public bool ReadOnlyAfterSeed { get; set; } = true;

    [Required]
    public string ServiceName { get; set; } = string.Empty;
}
