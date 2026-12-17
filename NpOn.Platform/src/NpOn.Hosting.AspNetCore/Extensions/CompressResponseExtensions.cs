using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NpOn.Hosting.AspNetCore.Options;

namespace NpOn.Hosting.AspNetCore.Extensions;

public static class CompressResponseExtensions
{
    public static IServiceCollection AddNpOnResponseCompression(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<ResponseCompressionConfigOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var opts = new ResponseCompressionConfigOptions();
        if (configuration is not null)
        {
            configuration.GetSection($"{HostingOptions.SectionName}:ResponseCompression").Bind(opts);
        }

        configure?.Invoke(opts);

        if (opts.Enabled)
        {
            IEnumerable<string> mimeTypes = ResponseCompressionDefaults.MimeTypes;
            if (opts.Extended)
            {
                mimeTypes = mimeTypes.Concat(["application/octet-stream", "application/json"]);
            }

            services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.MimeTypes = mimeTypes;
            });
        }

        return services;
    }

    public static IApplicationBuilder UseNpOnResponseCompressionIfEnabled(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        HostingOptions? opts = app.ApplicationServices.GetService<IOptions<HostingOptions>>()?.Value;
        if (opts?.ResponseCompression.Enabled == true)
        {
            app.UseResponseCompression();
        }

        return app;
    }
}
