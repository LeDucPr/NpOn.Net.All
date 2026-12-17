using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using NpOn.Grpc.Options;

namespace NpOn.Grpc.Auth;

/// <summary>
/// Resolves inter-service authentication mode, transport limits, proxy rules, and service identity aliases
/// from strongly-typed <see cref="InterServiceAuthOptions"/> and <see cref="NpOnGrpcOptions"/>.
/// </summary>
public static class InterServiceAuthConfigHelper
{
    public const string DefaultServiceMeshTrustDomain = "cluster.local";
    public const int DefaultGrpcMaxMessageSizeBytes = 30 * 1024 * 1024;
    public const int DefaultGrpcTimeoutSeconds = 60;
    public const int DefaultGrpcMaxConnectionsPerServer = 128;
    public const int DefaultForwardedHeadersLimit = 1;
    public const int DefaultGrpcConnectTimeoutSeconds = 15;

    private static readonly string[] DefaultTrustedProxyIps = ["127.0.0.1", "::1"];

    private static readonly IReadOnlyDictionary<EInterServiceIdentity, string[]> IdentityAliases =
        new Dictionary<EInterServiceIdentity, string[]>
        {
            [EInterServiceIdentity.Sso] = ["SSO", "sso", "sso-controller"],
            [EInterServiceIdentity.AccountService] = ["AccountService", "accountservice", "account-service"],
            [EInterServiceIdentity.TrackerService] = ["TrackerService", "trackerservice", "tracker-service"]
        };

    public static EInterServiceAuthMode ResolveAuthMode(InterServiceAuthOptions? options = null)
        => options?.ResolveEffectiveAuthMode() ?? EInterServiceAuthMode.Jwt;

    public static IReadOnlyList<string> GetAllowedIdentities(
        InterServiceAuthOptions? options,
        IEnumerable<EInterServiceIdentity>? defaultWhitelist = null)
    {
        IReadOnlyList<string> configured = ParseCsvList(options?.AllowedIdentities);
        if (configured.Count > 0)
        {
            var expanded = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in configured)
            {
                if (TryResolveEnumIdentity(entry, out EInterServiceIdentity enumIdentity))
                {
                    foreach (string alias in ResolveIdentityAliases(enumIdentity))
                    {
                        if (seen.Add(alias))
                            expanded.Add(alias);
                    }
                }
                else if (seen.Add(entry))
                {
                    expanded.Add(entry);
                }
            }

            return expanded;
        }

        return defaultWhitelist != null ? ResolveIdentityAliases(defaultWhitelist) : [];
    }

    public static IReadOnlyList<string> ResolveIdentityAliases(EInterServiceIdentity identity)
        => IdentityAliases.TryGetValue(identity, out string[]? aliases) ? aliases : [];

    public static IReadOnlyList<string> ResolveIdentityAliases(IEnumerable<EInterServiceIdentity>? identities)
    {
        if (identities == null)
            return [];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (EInterServiceIdentity identity in identities)
        {
            foreach (string alias in ResolveIdentityAliases(identity))
            {
                if (seen.Add(alias))
                    result.Add(alias);
            }
        }

        return result;
    }

    public static IReadOnlyList<string> GetTrustedProxyIps(InterServiceAuthOptions? options = null)
    {
        IReadOnlyList<string> configured = ParseCsvList(options?.ServiceMesh.TrustedProxyIps);
        return configured.Count > 0 ? configured : DefaultTrustedProxyIps;
    }

    public static string GetServiceMeshTrustDomain(InterServiceAuthOptions? options = null)
    {
        string? configured = options?.ServiceMesh.TrustDomain;
        return string.IsNullOrWhiteSpace(configured) ? DefaultServiceMeshTrustDomain : configured.Trim();
    }

    public static IReadOnlyList<string> GetServerSanHosts(InterServiceAuthOptions? options = null)
        => ParseCsvList(options?.Certificate.ServerSanHosts);

    public static IReadOnlyList<string> ParseCsvList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        string[] parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? [] : parts;
    }

    private static bool TryResolveEnumIdentity(string value, out EInterServiceIdentity identity)
    {
        string trimmed = value.Trim();
        if (Enum.TryParse(trimmed, ignoreCase: true, out identity) && Enum.IsDefined(identity))
            return true;

        foreach (KeyValuePair<EInterServiceIdentity, string[]> pair in IdentityAliases)
        {
            foreach (string alias in pair.Value)
            {
                if (alias.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    identity = pair.Key;
                    return true;
                }
            }
        }

        identity = default;
        return false;
    }
}
