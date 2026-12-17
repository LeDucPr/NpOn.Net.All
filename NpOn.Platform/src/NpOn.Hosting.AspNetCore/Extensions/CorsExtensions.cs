using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NpOn.Hosting.AspNetCore.Options;

namespace NpOn.Hosting.AspNetCore.Extensions;

public static class CorsExtensions
{
    public static IServiceCollection AddNpOnCors(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<CorsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        OptionsBuilder<CorsOptions> optionsBuilder = services.AddOptions<CorsOptions>();
        if (configuration is not null)
        {
            optionsBuilder.Bind(configuration.GetSection(CorsOptions.SectionName));
        }
        else if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            optionsBuilder.BindConfiguration(CorsOptions.SectionName);
        }

        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder.ValidateDataAnnotations().ValidateOnStart();

        var resolved = new CorsOptions();
        if (configuration is not null)
        {
            configuration.GetSection(CorsOptions.SectionName).Bind(resolved);
        }
        configure?.Invoke(resolved);

        services.AddCors();
        services.AddOptions<Microsoft.AspNetCore.Cors.Infrastructure.CorsOptions>()
            .Configure<IOptions<CorsOptions>>((corsInfra, corsAccessor) =>
            {
                CorsOptions cfg = corsAccessor.Value;
                if (string.IsNullOrWhiteSpace(cfg.Origins) || string.IsNullOrWhiteSpace(cfg.Policy))
                    return;

                string[] configs = cfg.Origins
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                bool isAllowAll = configs.Contains("*");

                if (!string.IsNullOrWhiteSpace(cfg.AutoAddCredential))
                {
                    string prefix = cfg.AutoAddCredential.Trim();
                    configs = configs
                        .Select(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? p : $"{prefix}://{p}")
                        .ToArray();
                }

                corsInfra.AddPolicy(cfg.Policy.Trim(), policyBuilder =>
                {
                    if (isAllowAll)
                        policyBuilder.SetIsOriginAllowed(_ => true);
                    else
                        policyBuilder.WithOrigins(configs);

                    policyBuilder.AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials()
                        .WithExposedHeaders("X-Trace-Id", "X-Correlation-Id", "X-Request-Id", "traceparent");
                });
            });

        return services;
    }
}
