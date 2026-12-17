using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Auth;
using NpOn.Grpc.Options;
using NpOn.Hosting.AspNetCore.Options;

namespace NpOn.Hosting.AspNetCore.Extensions;

public static class ForwardHeaderExtensions
{
    public static IServiceCollection AddNpOnForwardedHeaders(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<HostingOptions>, IOptions<InterServiceAuthOptions>>(
                (options, hostingAccessor, authAccessor) =>
                {
                    HostingOptions hosting = hostingAccessor.Value;
                    InterServiceAuthOptions auth = authAccessor.Value;

                    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                    if (hosting.IsUseMultiDomain)
                        options.ForwardedHeaders |= ForwardedHeaders.XForwardedHost;

                    options.ForwardLimit = InterServiceAuthConfigHelper.DefaultForwardedHeadersLimit;

                    if (!options.KnownProxies.Contains(IPAddress.Loopback))
                        options.KnownProxies.Add(IPAddress.Loopback);
                    if (!options.KnownProxies.Contains(IPAddress.IPv6Loopback))
                        options.KnownProxies.Add(IPAddress.IPv6Loopback);

                    IReadOnlyList<string> configuredProxies =
                        InterServiceAuthConfigHelper.ParseCsvList(hosting.TrustedForwardedProxies);
                    IReadOnlyList<string> trusted = configuredProxies.Count > 0
                        ? configuredProxies
                        : InterServiceAuthConfigHelper.GetTrustedProxyIps(auth);

                    foreach (string entry in trusted)
                    {
                        if (entry.Contains('/', StringComparison.Ordinal))
                        {
                            if (System.Net.IPNetwork.TryParse(entry, out System.Net.IPNetwork network) &&
                                !options.KnownIPNetworks.Contains(network))
                            {
                                options.KnownIPNetworks.Add(network);
                            }
                        }
                        else if (IPAddress.TryParse(entry, out IPAddress? ip) &&
                                 !options.KnownProxies.Contains(ip))
                        {
                            options.KnownProxies.Add(ip);
                        }
                    }
                });

        return services;
    }
}
