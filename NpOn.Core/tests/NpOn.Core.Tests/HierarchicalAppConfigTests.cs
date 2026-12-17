using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Common.Extensions.NpOn.CommonMode;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace NpOn.Core.Tests;

/// <summary>
/// Core-scoped tests for hierarchical configuration key resolution via stateless
/// <see cref="IConfiguration"/> extensions (<see cref="ApplicationConfigMode"/>)
/// and <see cref="IOptions{TOptions}"/> binding with <c>ValidateDataAnnotations().ValidateOnStart()</c>.
/// </summary>
public class HierarchicalAppConfigTests
{
    public sealed record SampleCoreEndpointOptions
    {
        [Required]
        public string ServiceName { get; init; } = string.Empty;

        [Range(1, 65535)]
        public int Port { get; init; }

        [Required]
        public string ConnectionString { get; init; } = string.Empty;
    }

    [Fact]
    public void AllAppConfigAndUrlEnumMembers_ShouldUseHierarchicalCanonicalKeys()
    {
        foreach (EApplicationConfiguration member in Enum.GetValues<EApplicationConfiguration>())
        {
            string canonical = member.GetCanonicalConfigKey();
            Assert.False(string.IsNullOrWhiteSpace(canonical), $"{member} must have a canonical config key.");
            Assert.Contains(":", canonical, StringComparison.Ordinal);
        }

        foreach (EUrlConfiguration member in Enum.GetValues<EUrlConfiguration>())
        {
            string canonical = member.GetCanonicalConfigKey();
            Assert.StartsWith("ServiceUrls:", canonical, StringComparison.Ordinal);
        }

        Assert.Equal("InterService:Certificate:ValidityDays",
            EApplicationConfiguration.InterServiceCertificateValidityDays.GetCanonicalConfigKey());
        Assert.Equal("Kestrel:EndpointDefaults:Protocols",
            EApplicationConfiguration.KestrelServerOptions.GetCanonicalConfigKey());
    }

    [Fact]
    public void ApplicationConfigMode_MustNotExposeStaticConfigsStore()
    {
        PropertyInfo? legacyConfigsProp = typeof(ApplicationConfigMode)
            .GetProperty("Configs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo? legacyConfigsField = typeof(ApplicationConfigMode)
            .GetField("Configs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

        Assert.Null(legacyConfigsProp);
        Assert.Null(legacyConfigsField);
    }

    [Fact]
    public void ResolveConfigValue_ShouldRespectProviderPrecedenceAcrossHierarchicalAndLegacyKeys()
    {
        var yamlLayer = new Dictionary<string, string?>
        {
            ["InterService:AuthMode"] = "Jwt",
            ["InterService:Certificate:ValidityDays"] = "90",
            ["Databases:Postgres:ConnectionNumber"] = "100",
            ["ServiceUrls:Account"] = "http://localhost:40004"
        };

        var envLayer = new Dictionary<string, string?>
        {
            ["InterServiceAuthMode"] = "ServiceMesh",
            ["InterService:Certificate:ValidityDays"] = "180",
            ["InterServiceCertificateValidityDays"] = "45",
            ["AccountServiceUrl"] = "http://account-service.npon-apps.svc.cluster.local:40004"
        };

        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(yamlLayer)
            .AddInMemoryCollection(envLayer)
            .Build();

        Assert.Equal("ServiceMesh", config.ResolveConfigValue(EApplicationConfiguration.InterServiceAuthMode));
        Assert.Equal("http://account-service.npon-apps.svc.cluster.local:40004",
            config.ResolveConfigValue(EUrlConfiguration.AccountServiceUrl));
        Assert.Equal("180", config.ResolveConfigValue(EApplicationConfiguration.InterServiceCertificateValidityDays));
        Assert.Equal("100", config.ResolveConfigValue(EApplicationConfiguration.PostgresConnectionNumber));
    }

    [Fact]
    public void ResolveConfigValue_And_GetConfigLookupKeys_ShouldResolveHierarchicalHostKeys()
    {
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Host:Domain"] = "http://0.0.0.0",
                ["Host:Port"] = "14023",
                ["Grpc:DnsRefreshIntervalSeconds"] = "60"
            })
            .Build();

        Assert.Equal("http://0.0.0.0", config.ResolveConfigValue(EApplicationConfiguration.HostDomain));
        Assert.Equal("14023", config.ResolveConfigValue(EApplicationConfiguration.HostPort));
        Assert.Equal("60", config.ResolveConfigValue(EApplicationConfiguration.DnsRefreshInterval));

        IReadOnlyList<string> dnsKeys = EApplicationConfiguration.DnsRefreshInterval.GetConfigLookupKeys();
        Assert.Equal("Grpc:DnsRefreshIntervalSeconds", dnsKeys[0]);
        Assert.Contains("DnsResolverFactory", dnsKeys);
    }

    [Fact]
    public void IOptions_BindConfiguration_WithValidateDataAnnotationsAndValidateOnStart_ShouldBindValidAndRejectInvalid()
    {
        IConfiguration validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Endpoint:ServiceName"] = "AccountService",
                ["Endpoint:Port"] = "40004",
                ["Endpoint:ConnectionString"] = "Host=localhost;Database=account"
            })
            .Build();

        var validServices = new ServiceCollection();
        validServices.AddOptions<SampleCoreEndpointOptions>()
            .Bind(validConfig.GetSection("Endpoint"))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        using var validSp = validServices.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        SampleCoreEndpointOptions resolved = validSp.GetRequiredService<IOptions<SampleCoreEndpointOptions>>().Value;
        Assert.Equal("AccountService", resolved.ServiceName);
        Assert.Equal(40004, resolved.Port);
        Assert.Equal("Host=localhost;Database=account", resolved.ConnectionString);

        IConfiguration invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Endpoint:ServiceName"] = "AccountService",
                ["Endpoint:Port"] = "0"
            })
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddOptions<SampleCoreEndpointOptions>()
            .Bind(invalidConfig.GetSection("Endpoint"))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        using var invalidSp = invalidServices.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() =>
            invalidSp.GetRequiredService<IOptions<SampleCoreEndpointOptions>>().Value);
    }
}
