using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace NpOn.LocalQueryCatalog;

/// <summary>
/// Dependency injection registration extensions for <c>NpOn.LocalQueryCatalog</c>.
/// </summary>
public static class LocalQueryCatalogServiceCollectionExtensions
{
    public static IServiceCollection AddNpOnLocalQueryCatalog(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = LocalQueryCatalogOptions.SectionName,
        Action<LocalQueryCatalogOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        OptionsBuilder<LocalQueryCatalogOptions> optionsBuilder = services
            .AddOptions<LocalQueryCatalogOptions>()
            .Bind(configuration.GetSection(sectionName));

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();

        services.TryAddSingleton<ILocalQueryCatalogClient, SqliteLocalQueryCatalogClient>();
        return services;
    }

    public static IServiceCollection AddNpOnLocalQueryCatalog(
        this IServiceCollection services,
        Action<LocalQueryCatalogOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<LocalQueryCatalogOptions>()
            .Configure(configure)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.TryAddSingleton<ILocalQueryCatalogClient, SqliteLocalQueryCatalogClient>();
        return services;
    }

    public static IServiceCollection AddNpOnLocalQueryCatalog(
        this IServiceCollection services,
        string sectionName = LocalQueryCatalogOptions.SectionName,
        Action<LocalQueryCatalogOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        OptionsBuilder<LocalQueryCatalogOptions> optionsBuilder = services
            .AddOptions<LocalQueryCatalogOptions>()
            .BindConfiguration(sectionName);

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();

        services.TryAddSingleton<ILocalQueryCatalogClient, SqliteLocalQueryCatalogClient>();
        return services;
    }
}
