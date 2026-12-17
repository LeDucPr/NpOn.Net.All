using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NpOn.Hosting.AspNetCore.Options;

namespace NpOn.Hosting.AspNetCore;

/// <summary>
/// Full HTTP Edge / Gateway host base class using <see cref="WebApplication.CreateBuilder(string[])"/>
/// with <c>ValidateScopes = true</c> and <c>ValidateOnBuild = true</c>, configuring MVC controllers,
/// <see cref="GuidEmptyAsNullConverter"/>, CORS, Rate Limiting, ForwardedHeaders, DataProtection,
/// JWKS Edge authentication, and ThreadPool min-threads from <see cref="IOptions{HostingAppOptions}"/> after host initialization.
/// </summary>
public abstract class HttpEdgeProgram(string[] args) : CommonProgram(args)
{
    protected sealed override WebApplicationBuilder CreateWebApplicationBuilder(string[] args)
        => WebApplication.CreateBuilder(args);

    protected override void OnHostBuilt(WebApplication app)
    {
        base.OnHostBuilt(app);

        HostingAppOptions? appOpts = app.Services.GetService<IOptions<HostingAppOptions>>()?.Value;
        int workerThreads = appOpts?.WorkerThreadMin ?? 0;
        if (workerThreads > 0)
        {
            ThreadPool.SetMinThreads(workerThreads: workerThreads, completionPortThreads: workerThreads);
        }
    }

    protected override Task ConfigureServices(IServiceCollection services)
    {
        if (UseControllers)
        {
            services.AddControllers().AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
                options.JsonSerializerOptions.Converters.Add(new GuidEmptyAsNullConverter());
            });
        }

        return Task.CompletedTask;
    }

    protected override Task ConfigurePipeline(WebApplication app) => Task.CompletedTask;
}
