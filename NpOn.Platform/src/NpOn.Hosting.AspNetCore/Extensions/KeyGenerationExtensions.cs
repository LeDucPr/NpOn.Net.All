using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NpOn.Hosting.AspNetCore.Options;

namespace NpOn.Hosting.AspNetCore.Extensions;

public static class KeyGenerationExtensions
{
    /// <summary>
    /// Registers ASP.NET Core DataProtection with AES-256 + HMAC-SHA512 and lazy filesystem key repository setup.
    /// </summary>
    public static IServiceCollection AddDefaultDataProtection(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        OptionsBuilder<DataProtectionConfigOptions> dpOptsBuilder = services.AddOptions<DataProtectionConfigOptions>();
        if (configuration is not null)
        {
            dpOptsBuilder.Bind(configuration.GetSection(DataProtectionConfigOptions.SectionName));
        }
        else if (services.Any(d => d.ServiceType == typeof(IConfiguration)))
        {
            dpOptsBuilder.BindConfiguration(DataProtectionConfigOptions.SectionName);
        }

        dpOptsBuilder.ValidateDataAnnotations().ValidateOnStart();

        var appOptions = new HostingAppOptions();
        if (configuration is not null)
        {
            configuration.GetSection(HostingAppOptions.SectionName).Bind(appOptions);
        }

        var dpConfig = new DataProtectionConfigOptions();
        if (configuration is not null)
        {
            configuration.GetSection(DataProtectionConfigOptions.SectionName).Bind(dpConfig);
        }

        string resolvedAppName = string.IsNullOrWhiteSpace(appOptions.Name) ? "NpOnApp" : appOptions.Name.Trim();

        IDataProtectionBuilder dataProtectionBuilder = services.AddDataProtection()
            .SetApplicationName(resolvedAppName)
            .UseCustomCryptographicAlgorithms(new ManagedAuthenticatedEncryptorConfiguration
            {
                EncryptionAlgorithmType = typeof(Aes),
                EncryptionAlgorithmKeySize = 256,
                ValidationAlgorithmType = typeof(HMACSHA512)
            });

        if (!dpConfig.AutomaticKeyGeneration)
            dataProtectionBuilder.DisableAutomaticKeyGeneration();

        services.AddOptions<KeyManagementOptions>()
            .Configure<ILoggerFactory, IOptions<HostingAppOptions>>((kmOptions, loggerFactory, appOptsAccessor) =>
            {
                string name = string.IsNullOrWhiteSpace(appOptsAccessor.Value.Name)
                    ? resolvedAppName
                    : appOptsAccessor.Value.Name.Trim();
                ILogger logger = loggerFactory.CreateLogger(nameof(KeyGenerationExtensions));
                string keyPath = ResolveKeyDirectory(name, logger);
                kmOptions.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(keyPath), loggerFactory);
            });

        return services;
    }

    private static string ResolveKeyDirectory(string appName, ILogger logger)
    {
        string primaryPath = OperatingSystem.IsLinux() && Directory.Exists("/home/app")
            ? Path.Combine("/home/app", ".aspnet", appName, "DataProtection-Keys")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName, "DataProtection-Keys");

        try
        {
            if (!Directory.Exists(primaryPath))
                Directory.CreateDirectory(primaryPath);
            return primaryPath;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            string fallbackPath = Path.Combine(Path.GetTempPath(), appName, "Keys");
            logger.LogWarning(ex,
                "Could not create DataProtection key path '{PrimaryPath}'. Falling back to '{FallbackPath}'.",
                primaryPath,
                fallbackPath);
            if (!Directory.Exists(fallbackPath))
                Directory.CreateDirectory(fallbackPath);
            return fallbackPath;
        }
    }
}
