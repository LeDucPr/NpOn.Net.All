using System.Net;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Options;

namespace NpOn.Grpc.Auth;

/// <summary>
/// Enforces inter-service authentication (JWT, mTLS, or ServiceMesh XFCC) on gRPC and protected microservice endpoints
/// using pure constructor DI (zero Service Locator).
/// </summary>
public class GrpcServerAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<GrpcServerAuthMiddleware> _logger;
    private readonly IInterServiceTokenService? _tokenService;
    private readonly IInterServiceCertificateService? _certificateService;
    private readonly bool _requireAuth;
    private readonly EInterServiceAuthMode _authMode;
    private readonly string _serviceMeshTrustDomain;
    private readonly IReadOnlyList<IpCidrRule> _trustedProxies;
    private readonly HashSet<string>? _allowedIdentities;
    private readonly bool _protectAllNonAnonymousEndpoints;
    private readonly PathString[] _restApiPathPrefixes;

    public GrpcServerAuthMiddleware(
        RequestDelegate next,
        ILogger<GrpcServerAuthMiddleware> logger,
        IOptions<InterServiceAuthOptions>? authOptions = null,
        IInterServiceTokenService? tokenService = null,
        IInterServiceCertificateService? certificateService = null)
        : this(
            next,
            logger,
            authOptions?.Value.RequireAuth ?? true,
            authOptions?.Value.ResolveEffectiveAuthMode() ?? EInterServiceAuthMode.Jwt,
            authOptions?.Value.ServiceMesh.TrustDomain,
            InterServiceAuthConfigHelper.GetTrustedProxyIps(authOptions?.Value),
            InterServiceAuthConfigHelper.GetAllowedIdentities(authOptions?.Value),
            protectAllNonAnonymousEndpoints: false,
            tokenService: tokenService,
            certificateService: certificateService,
            authOptions: authOptions,
            restApiPathPrefixes: authOptions?.Value.RestApiPathPrefixes)
    {
    }

    public GrpcServerAuthMiddleware(
        RequestDelegate next,
        ILogger<GrpcServerAuthMiddleware> logger,
        bool requireAuth,
        EInterServiceAuthMode authMode,
        string? serviceMeshTrustDomain = null,
        IReadOnlyCollection<string>? trustedProxyIps = null,
        IReadOnlyCollection<string>? allowedIdentities = null,
        bool protectAllNonAnonymousEndpoints = false,
        IInterServiceTokenService? tokenService = null,
        IInterServiceCertificateService? certificateService = null,
        IOptions<InterServiceAuthOptions>? authOptions = null,
        IReadOnlyCollection<string>? restApiPathPrefixes = null)
    {
        _next = next;
        _logger = logger;
        _tokenService = tokenService;
        _certificateService = certificateService;
        _requireAuth = requireAuth;
        _authMode = authMode;
        _protectAllNonAnonymousEndpoints = protectAllNonAnonymousEndpoints;
        _serviceMeshTrustDomain = !string.IsNullOrWhiteSpace(serviceMeshTrustDomain)
            ? serviceMeshTrustDomain.Trim()
            : InterServiceAuthConfigHelper.DefaultServiceMeshTrustDomain;

        IReadOnlyCollection<string> proxyList = trustedProxyIps is { Count: > 0 }
            ? trustedProxyIps
            : InterServiceAuthConfigHelper.GetTrustedProxyIps();
        _trustedProxies = ParseProxyRules(proxyList);

        _allowedIdentities = allowedIdentities is { Count: > 0 }
            ? new HashSet<string>(
                allowedIdentities.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()),
                StringComparer.OrdinalIgnoreCase)
            : null;

        IReadOnlyCollection<string>? configuredPrefixes = restApiPathPrefixes ?? authOptions?.Value.RestApiPathPrefixes;
        _restApiPathPrefixes = NormalizeRestApiPathPrefixes(
            configuredPrefixes ?? InterServiceAuthOptions.DefaultRestApiPathPrefixes);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_requireAuth)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<IAllowAnonymous>() != null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        bool isGrpc = context.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;
        bool isRestApi = IsRestApiPath(context.Request.Path);

        if (!_protectAllNonAnonymousEndpoints && !isGrpc && (isRestApi || endpoint is null))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        bool authenticated = _authMode switch
        {
            EInterServiceAuthMode.Mtls => TryAuthenticateMtls(context),
            EInterServiceAuthMode.ServiceMesh => TryAuthenticateServiceMesh(context),
            _ => TryAuthenticateJwt(context)
        };

        if (authenticated)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    private bool TryAuthenticateMtls(HttpContext context)
    {
        if (_certificateService is null)
        {
            _logger.LogWarning("mTLS authentication failed: IInterServiceCertificateService is not registered.");
            return false;
        }

        var clientCert = context.Connection.ClientCertificate;
        if (clientCert == null)
        {
            _logger.LogWarning("mTLS authentication failed from {RemoteIpAddress}: no client certificate presented.",
                context.Connection.RemoteIpAddress);
            return false;
        }

        if (!_certificateService.ValidateClientCertificate(clientCert))
        {
            _logger.LogWarning("mTLS certificate validation failed from {RemoteIpAddress}, Subject={Subject}",
                context.Connection.RemoteIpAddress, clientCert.Subject);
            return false;
        }

        _certificateService.TryExtractServiceIdentity(clientCert, out string? identity);
        if (!IsIdentityAllowed(identity, clientCert.Subject))
        {
            _logger.LogWarning("mTLS identity {Identity} is not authorized from {RemoteIpAddress}",
                identity ?? clientCert.Subject, context.Connection.RemoteIpAddress);
            return false;
        }

        context.Items[GrpcAuthHttpContextKeys.AuthMethod] = "mTLS";
        context.Items[GrpcAuthHttpContextKeys.ClientCertSubject] = clientCert.Subject;
        if (!string.IsNullOrWhiteSpace(identity))
            context.Items[GrpcAuthHttpContextKeys.ServiceName] = identity;

        return true;
    }

    private bool TryAuthenticateServiceMesh(HttpContext context)
    {
        IPAddress? peerIp = context.Items.TryGetValue(DefaultHeaderConstant.RawRemoteIpContextItemKey, out object? rawObj) &&
                            rawObj is IPAddress rawIp
            ? rawIp
            : context.Connection.RemoteIpAddress;

        if (!IsTrustedProxy(peerIp))
        {
            _logger.LogWarning("ServiceMesh authentication failed: untrusted remote IP {RemoteIpAddress}", peerIp);
            return false;
        }

        string? xfccHeader = context.Request.Headers[DefaultHeaderConstant.GrpcForwardedClientCert].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(xfccHeader))
        {
            _logger.LogWarning("ServiceMesh authentication failed from {RemoteIpAddress}: missing {Header}",
                context.Connection.RemoteIpAddress, DefaultHeaderConstant.GrpcForwardedClientCert);
            return false;
        }

        if (!TryParseXfcc(xfccHeader, _serviceMeshTrustDomain, out string? spiffeId, out string? serviceName, out string? subject))
        {
            _logger.LogWarning("ServiceMesh authentication failed from {RemoteIpAddress}: invalid or untrusted XFCC header",
                context.Connection.RemoteIpAddress);
            return false;
        }

        if (!IsIdentityAllowed(spiffeId, serviceName, subject))
        {
            _logger.LogWarning("ServiceMesh identity {SpiffeId} / {ServiceName} is not authorized",
                spiffeId ?? subject, serviceName);
            return false;
        }

        context.Items[GrpcAuthHttpContextKeys.AuthMethod] = "ServiceMesh";
        if (!string.IsNullOrWhiteSpace(spiffeId))
            context.Items[GrpcAuthHttpContextKeys.SpiffeId] = spiffeId;
        if (!string.IsNullOrWhiteSpace(serviceName))
            context.Items[GrpcAuthHttpContextKeys.ServiceName] = serviceName;

        return true;
    }

    private bool TryAuthenticateJwt(HttpContext context)
    {
        if (_tokenService is null)
        {
            _logger.LogWarning("JWT authentication failed from {RemoteIpAddress}: IInterServiceTokenService not registered.",
                context.Connection.RemoteIpAddress);
            return false;
        }

        string? token = context.Request.Headers[DefaultHeaderConstant.GrpcInterServiceAuthToken].FirstOrDefault();
        string? headerServiceName = context.Request.Headers[DefaultHeaderConstant.GrpcInterServiceServiceName].FirstOrDefault();

        if (string.IsNullOrEmpty(token))
        {
            _logger.LogWarning("JWT authentication failed from {RemoteIpAddress}: missing token.",
                context.Connection.RemoteIpAddress);
            return false;
        }

        if (!_tokenService.ValidateToken(token, out var principal) || principal == null)
        {
            _logger.LogWarning("JWT token validation failed from {RemoteIpAddress}",
                context.Connection.RemoteIpAddress);
            return false;
        }

        string? serviceClaim = principal.FindFirst("service_name")?.Value;
        string? resolvedService = !string.IsNullOrWhiteSpace(serviceClaim) ? serviceClaim : headerServiceName;

        if (!IsIdentityAllowed(resolvedService))
        {
            _logger.LogWarning("JWT identity {ServiceName} is not authorized from {RemoteIpAddress}",
                resolvedService, context.Connection.RemoteIpAddress);
            return false;
        }

        context.Items[GrpcAuthHttpContextKeys.AuthMethod] = "JWT";
        context.Items[GrpcAuthHttpContextKeys.ServiceName] = resolvedService;
        return true;
    }

    private bool IsRestApiPath(PathString requestPath)
    {
        foreach (PathString prefix in _restApiPathPrefixes)
        {
            if (requestPath.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static PathString[] NormalizeRestApiPathPrefixes(IReadOnlyCollection<string> prefixes)
    {
        if (prefixes.Count == 0)
            return [];

        var normalized = new List<PathString>(prefixes.Count);
        foreach (string raw in prefixes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string trimmed = raw.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(trimmed))
                continue;

            if (!trimmed.StartsWith('/'))
                trimmed = "/" + trimmed;

            normalized.Add(new PathString(trimmed));
        }

        return [.. normalized];
    }

    private bool IsIdentityAllowed(params string?[] candidates)
    {
        if (_allowedIdentities == null || _allowedIdentities.Count == 0)
            return true;

        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && _allowedIdentities.Contains(candidate.Trim()))
                return true;
        }

        return false;
    }

    private bool IsTrustedProxy(IPAddress? remoteIp)
    {
        if (remoteIp == null)
            return false;

        IPAddress normalized = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        foreach (IpCidrRule rule in _trustedProxies)
        {
            if (rule.Matches(normalized))
                return true;
        }

        return false;
    }

    private static List<IpCidrRule> ParseProxyRules(IReadOnlyCollection<string> rules)
    {
        var parsed = new List<IpCidrRule>(rules.Count);
        foreach (string raw in rules)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string trimmed = raw.Trim();
            int slashIdx = trimmed.IndexOf('/');
            if (slashIdx > 0)
            {
                if (IPAddress.TryParse(trimmed[..slashIdx], out IPAddress? netIp) &&
                    int.TryParse(trimmed[(slashIdx + 1)..], out int prefixLen))
                {
                    IPAddress normalizedNet = netIp.IsIPv4MappedToIPv6 ? netIp.MapToIPv4() : netIp;
                    parsed.Add(new IpCidrRule(normalizedNet, prefixLen));
                }
            }
            else if (IPAddress.TryParse(trimmed, out IPAddress? singleIp))
            {
                IPAddress normalizedIp = singleIp.IsIPv4MappedToIPv6 ? singleIp.MapToIPv4() : singleIp;
                int maxBits = normalizedIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
                parsed.Add(new IpCidrRule(normalizedIp, maxBits));
            }
        }

        return parsed;
    }

    internal static bool TryParseXfcc(
        string header,
        string expectedTrustDomain,
        out string? spiffeId,
        out string? serviceName,
        out string? subject)
    {
        spiffeId = null;
        serviceName = null;
        subject = null;

        string? candidateUri = null;
        string? candidateSubject = null;

        foreach (string pair in SplitOutsideQuotes(header, ';', ','))
        {
            int eqIdx = pair.IndexOf('=');
            if (eqIdx <= 0)
                continue;

            string key = pair[..eqIdx].Trim();
            string val = Unquote(pair[(eqIdx + 1)..].Trim());

            if (key.Equals("URI", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
            {
                candidateUri ??= val;
            }
            else if (key.Equals("Subject", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
            {
                candidateSubject ??= val;
            }
        }

        if (!string.IsNullOrWhiteSpace(candidateUri))
        {
            if (!Uri.TryCreate(candidateUri, UriKind.Absolute, out Uri? uri) ||
                !uri.Scheme.Equals("spiffe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedTrustDomain) &&
                !uri.Host.Equals(expectedTrustDomain, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            spiffeId = uri.AbsoluteUri;
            serviceName = ExtractServiceFromSpiffePath(uri);
            subject = candidateSubject;
            return !string.IsNullOrWhiteSpace(serviceName);
        }

        if (!string.IsNullOrWhiteSpace(candidateSubject))
        {
            subject = candidateSubject;
            serviceName = ExtractCnFromSubject(candidateSubject) ?? candidateSubject;
            return !string.IsNullOrWhiteSpace(serviceName);
        }

        return false;
    }

    private static string? ExtractServiceFromSpiffePath(Uri spiffeUri)
    {
        string path = spiffeUri.AbsolutePath.Trim('/');
        if (string.IsNullOrEmpty(path))
            return null;

        int lastSlash = path.LastIndexOf('/');
        return lastSlash >= 0 ? path[(lastSlash + 1)..] : path;
    }

    private static string? ExtractCnFromSubject(string subject)
    {
        foreach (string part in subject.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                return part[3..].Trim();
        }

        return null;
    }

    private static IEnumerable<string> SplitOutsideQuotes(string input, char sep1, char sep2)
    {
        bool inQuotes = false;
        int start = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"' && (i == 0 || input[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && (c == sep1 || c == sep2))
            {
                if (i > start)
                    yield return input[start..i];
                start = i + 1;
            }
        }

        if (start < input.Length)
            yield return input[start..];
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1];
        return value;
    }

    private readonly struct IpCidrRule(IPAddress network, int prefixLength)
    {
        private readonly byte[] _networkBytes = network.GetAddressBytes();
        private readonly int _prefixLength = Math.Clamp(prefixLength, 0, network.GetAddressBytes().Length * 8);

        public bool Matches(IPAddress candidate)
        {
            if (candidate.AddressFamily != network.AddressFamily)
                return false;

            byte[] candidateBytes = candidate.GetAddressBytes();
            int fullBytes = _prefixLength / 8;
            int remainingBits = _prefixLength % 8;

            for (int i = 0; i < fullBytes; i++)
            {
                if (_networkBytes[i] != candidateBytes[i])
                    return false;
            }

            if (remainingBits > 0)
            {
                byte mask = (byte)(0xFF << (8 - remainingBits));
                if ((_networkBytes[fullBytes] & mask) != (candidateBytes[fullBytes] & mask))
                    return false;
            }

            return true;
        }
    }
}

public static class GrpcServerAuthMiddlewareExtensions
{
    public static IApplicationBuilder UseGrpcServerAuth(this IApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseMiddleware<GrpcServerAuthMiddleware>();
    }

    public static IApplicationBuilder UseGrpcServerAuth(
        this IApplicationBuilder builder,
        bool requireAuth,
        EInterServiceAuthMode authMode,
        string? serviceMeshTrustDomain = null,
        IReadOnlyCollection<string>? trustedProxyIps = null,
        IReadOnlyCollection<string>? allowedIdentities = null,
        bool protectAllNonAnonymousEndpoints = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseMiddleware<GrpcServerAuthMiddleware>(
            requireAuth,
            authMode,
            serviceMeshTrustDomain ?? string.Empty,
            trustedProxyIps ?? Array.Empty<string>(),
            allowedIdentities ?? Array.Empty<string>(),
            protectAllNonAnonymousEndpoints);
    }

    public static IApplicationBuilder UseGrpcServerAuth(
        this IApplicationBuilder builder,
        bool requireAuth,
        EInterServiceAuthMode authMode,
        EInterServiceIdentity[] allowedIdentities,
        string? serviceMeshTrustDomain = null,
        IReadOnlyCollection<string>? trustedProxyIps = null,
        bool protectAllNonAnonymousEndpoints = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        IReadOnlyList<string> resolvedIdentities = InterServiceAuthConfigHelper.ResolveIdentityAliases(allowedIdentities);
        return builder.UseGrpcServerAuth(
            requireAuth,
            authMode,
            serviceMeshTrustDomain,
            trustedProxyIps,
            resolvedIdentities,
            protectAllNonAnonymousEndpoints);
    }
}
