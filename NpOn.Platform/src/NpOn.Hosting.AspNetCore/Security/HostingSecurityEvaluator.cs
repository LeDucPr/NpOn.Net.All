using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace NpOn.Hosting.AspNetCore.Security;

/// <summary>
/// Options and helpers for validating production secrets during host composition.
/// </summary>
public sealed record HostingSecretPolicyOptions
{
    public bool RequireJwtIssuerPrivateKey { get; set; }
}

public static class HostingSecurityEvaluator
{
    public static IReadOnlyList<string> ValidateHostSecrets(
        IConfiguration configuration,
        IHostEnvironment? hostEnvironment = null,
        HostingSecretPolicyOptions? policy = null)
    {
        bool requirePrivateKey = policy?.RequireJwtIssuerPrivateKey
                                 ?? ProductionSecretGuard.ShouldRequireJwtIssuerPrivateKey(configuration);
        return ProductionSecretGuard.Validate(configuration, hostEnvironment, requirePrivateKey);
    }
}
