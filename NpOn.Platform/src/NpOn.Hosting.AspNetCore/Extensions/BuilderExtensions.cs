using Common.Extensions.NpOn.CommonInternalCache.ObjectCachings;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace NpOn.Hosting.AspNetCore.Extensions;

public static class BuilderExtensions
{
    public static async Task<WebApplication> AddAppConfig(
        this WebApplication services,
        Func<WebApplication, Task<WebApplication>>? configure)
    {
        if (configure != null)
            await WrapperProcessers.Processer<WebApplication, WebApplication>(
                async app => await configure(app!).ConfigureAwait(false),
                services).ConfigureAwait(false);
        return services;
    }

    public static async Task<IServiceCollection> AddCollectionServices(
        this IServiceCollection services,
        Func<IServiceCollection, Task<IServiceCollection>>? configure)
    {
        if (configure != null)
            await WrapperProcessers.Processer<IServiceCollection, IServiceCollection>(
                async svc => await configure(svc!).ConfigureAwait(false),
                services).ConfigureAwait(false);
        return services;
    }
}
