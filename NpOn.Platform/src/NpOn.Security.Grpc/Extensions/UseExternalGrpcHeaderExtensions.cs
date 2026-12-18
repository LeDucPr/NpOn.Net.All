using Common.Extensions.NpOn.CommonEnums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NpOn.Grpc.Auth;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;

namespace NpOn.Security.Grpc.Extensions;

public static class UseExternalGrpcHeaderExtensions
{
    public static IServiceCollection AddExternalGrpcHeaderConfig(
        this IServiceCollection services,
        Action<ExternalGrpcHeaderOptions>? setupAction = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new ExternalGrpcHeaderOptions();
        setupAction?.Invoke(options);

        services.TryAddScoped<GrpcHeaderConfig>(provider =>
        {
            var headerDict = new Dictionary<string, string>(options.DefaultHeaders);
            var contextService = provider.GetService<ContextService>();
            if (contextService != null)
            {
                string? sessionId = contextService.GetSessionKey();
                if (!string.IsNullOrEmpty(sessionId))
                    headerDict["x-npon-session-id"] = sessionId;

                string ip = contextService.GetIp();
                if (!string.IsNullOrEmpty(ip))
                    headerDict["x-forwarded-for"] = ip;

                string? userId = contextService.GetAccountIdAsString();
                if (!string.IsNullOrEmpty(userId))
                    headerDict["x-npon-user-id"] = userId;

                string languageId = contextService.LanguageId;
                if (!string.IsNullOrEmpty(languageId))
                    headerDict["accept-language"] = languageId;

                string clientId = contextService.ClientId;
                if (!string.IsNullOrEmpty(clientId))
                    headerDict["x-npon-client-id"] = clientId;
            }

            return new GrpcHeaderConfig(EGrpcEndUseType.ExternalServer, headerDict);
        });

        return services;
    }

    public static IServiceCollection AddExternalGrpcHeaderDefaultMode(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddExternalGrpcHeaderConfig(options =>
        {
            options.DefaultHeaders["x-npon-origin"] = "external-grpc";
        });
    }
}
