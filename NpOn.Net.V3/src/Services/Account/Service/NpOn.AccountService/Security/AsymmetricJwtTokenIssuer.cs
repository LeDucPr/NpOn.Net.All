using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Common.Extensions.NpOn.CommonMode;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NpOn.Hosting.AspNetCore;
using NpOn.Security.Jwt;

namespace MicroServices.Account.Service.NpOn.AccountService.Security;

/// <summary>
/// Singleton asymmetric JWT token issuer (<c>ES256</c> default or <c>RS256</c>) and JWKS publisher.
/// Emits pure V3 standard claims (<c>sub</c>, <c>sid</c>, <c>jti</c>, <c>perm</c>, <c>perm_ver</c>,
/// <c>iat</c>, <c>exp</c>, <c>iss</c>, <c>aud</c>, <c>unique_name</c>, <c>auth_type</c>, <c>login_type</c>).
/// </summary>
public sealed class AsymmetricJwtTokenIssuer : IDisposable
{
    private readonly JwtIssuerOptions _options;
    private readonly JsonWebTokenHandler _tokenHandler = new() { SetDefaultTimesOnTokenCreation = false };
    private readonly AsymmetricAlgorithm _privateAlgorithm;
    private readonly SigningCredentials _signingCredentials;
    private readonly string _signingAlgorithm;
    private readonly string _jwksJson;
    private int _disposed;

    public AsymmetricJwtTokenIssuer(
        IOptions<JwtIssuerOptions> options,
        IConfiguration configuration,
        IHostEnvironment hostEnvironment,
        ILogger<AsymmetricJwtTokenIssuer> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(hostEnvironment);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        bool isDevEnvironment = ProductionSecretGuard.ResolveIsDevEnvironment(configuration, hostEnvironment);
        if (!isDevEnvironment && _options.AllowEphemeralDevKey)
        {
            throw new InvalidOperationException(
                "JwtIssuer:AllowEphemeralDevKey must be false outside Development.");
        }

        string normalizedAlg = _options.Algorithm.Trim().ToUpperInvariant();
        (_privateAlgorithm, SecurityKey signingKey, SecurityKey publicKey, _signingAlgorithm) =
            InitializeKeyMaterial(normalizedAlg, _options, isDevEnvironment, logger);

        _signingCredentials = new SigningCredentials(signingKey, _signingAlgorithm);
        _jwksJson = BuildJwksJson(publicKey, _signingAlgorithm);
    }

    public string KeyId => _signingCredentials.Kid ?? string.Empty;
    public string Algorithm => _signingAlgorithm;

    public IssuedJwtToken IssueToken(
        AccountRModel account,
        EAuthentication authType,
        ELoginType loginType,
        long permissionVersion,
        string? sessionId = null,
        string? jwtId = null)
    {
        ArgumentNullException.ThrowIfNull(account);

        DateTime nowUtc = DateTime.UtcNow;
        DateTime expiresAtUtc = nowUtc.AddMinutes(Math.Max(1, _options.AccessTokenExpiresMinutes));
        string effectiveSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? IndexerMode.CreateGuidV7().ToString("D")
            : sessionId;
        string effectiveJwtId = string.IsNullOrWhiteSpace(jwtId)
            ? IndexerMode.CreateGuidV7().ToString("D")
            : jwtId;

        long permissionMask = account.Permission is { } perm ? (long)perm : 0L;

        var claims = new Dictionary<string, object>
        {
            [SecurityClaimConstants.SubClaim] = account.Id.ToString("D"),
            [SecurityClaimConstants.SessionIdClaim] = effectiveSessionId,
            [SecurityClaimConstants.JwtIdClaim] = effectiveJwtId,
            [SecurityClaimConstants.PermissionBitmaskClaim] = permissionMask.ToString(CultureInfo.InvariantCulture),
            [SecurityClaimConstants.PermissionVersionClaim] = permissionVersion.ToString(CultureInfo.InvariantCulture),
            [SecurityClaimConstants.IssuedAtClaim] = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds(),
            [SecurityClaimConstants.UniqueNameClaim] = account.UserName ?? string.Empty,
            [SecurityClaimConstants.AuthTypeClaim] = ((int)authType).ToString(CultureInfo.InvariantCulture),
            [SecurityClaimConstants.LoginTypeClaim] = ((int)loginType).ToString(CultureInfo.InvariantCulture)
        };

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            Claims = claims,
            IssuedAt = nowUtc,
            NotBefore = nowUtc,
            Expires = expiresAtUtc,
            SigningCredentials = _signingCredentials
        };

        string accessToken = _tokenHandler.CreateToken(descriptor);
        return new IssuedJwtToken(accessToken, effectiveSessionId, effectiveJwtId, expiresAtUtc);
    }

    public string GetJwksJson() => _jwksJson;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _privateAlgorithm.Dispose();
        }
    }

    private static (AsymmetricAlgorithm Algorithm, SecurityKey SigningKey, SecurityKey PublicKey, string SigningAlg)
        InitializeKeyMaterial(
            string normalizedAlg,
            JwtIssuerOptions options,
            bool isDevEnvironment,
            ILogger<AsymmetricJwtTokenIssuer> logger)
    {
        string? pemContent = ResolvePrivateKeyPem(options);
        if (string.IsNullOrWhiteSpace(pemContent))
        {
            if (!isDevEnvironment || !options.AllowEphemeralDevKey)
            {
                throw new InvalidOperationException(
                    "JwtIssuer:PrivateKeyPem or JwtIssuer:PrivateKeyPath is required when ephemeral keys are disabled.");
            }

            logger.LogWarning(
                "AccountService generating ephemeral development {Algorithm} signing key. Configure JwtIssuer:PrivateKeyPem/PrivateKeyPath in production.",
                normalizedAlg);

            return normalizedAlg == SecurityAlgorithms.RsaSha256
                ? CreateEphemeralRsa(options.KeyId)
                : CreateEphemeralEcdsa(options.KeyId);
        }

        if (normalizedAlg == SecurityAlgorithms.RsaSha256)
        {
            var rsa = RSA.Create();
            rsa.ImportFromPem(pemContent);
            RSAParameters publicParams = rsa.ExportParameters(includePrivateParameters: false);
            var signingKey = new RsaSecurityKey(rsa);
            var publicKey = new RsaSecurityKey(publicParams);
            string kid = ResolveKeyId(options.KeyId, publicKey);
            signingKey.KeyId = kid;
            publicKey.KeyId = kid;
            return (rsa, signingKey, publicKey, SecurityAlgorithms.RsaSha256);
        }

        if (normalizedAlg != SecurityAlgorithms.EcdsaSha256)
        {
            throw new InvalidOperationException(
                $"Unsupported JwtIssuer:Algorithm '{options.Algorithm}'. Expected ES256 or RS256.");
        }

        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pemContent);
        ECParameters ecPublicParams = ecdsa.ExportParameters(includePrivateParameters: false);
        var ecdsaPubOnly = ECDsa.Create(ecPublicParams);
        var ecSigningKey = new ECDsaSecurityKey(ecdsa);
        var ecPublicKey = new ECDsaSecurityKey(ecdsaPubOnly);
        string ecKid = ResolveKeyId(options.KeyId, ecPublicKey);
        ecSigningKey.KeyId = ecKid;
        ecPublicKey.KeyId = ecKid;
        return (ecdsa, ecSigningKey, ecPublicKey, SecurityAlgorithms.EcdsaSha256);
    }

    private static (AsymmetricAlgorithm, SecurityKey, SecurityKey, string) CreateEphemeralEcdsa(string? configuredKid)
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters publicParams = ecdsa.ExportParameters(includePrivateParameters: false);
        var ecdsaPubOnly = ECDsa.Create(publicParams);
        var signingKey = new ECDsaSecurityKey(ecdsa);
        var publicKey = new ECDsaSecurityKey(ecdsaPubOnly);
        string kid = ResolveKeyId(configuredKid, publicKey);
        signingKey.KeyId = kid;
        publicKey.KeyId = kid;
        return (ecdsa, signingKey, publicKey, SecurityAlgorithms.EcdsaSha256);
    }

    private static (AsymmetricAlgorithm, SecurityKey, SecurityKey, string) CreateEphemeralRsa(string? configuredKid)
    {
        var rsa = RSA.Create(2048);
        RSAParameters publicParams = rsa.ExportParameters(includePrivateParameters: false);
        var signingKey = new RsaSecurityKey(rsa);
        var publicKey = new RsaSecurityKey(publicParams);
        string kid = ResolveKeyId(configuredKid, publicKey);
        signingKey.KeyId = kid;
        publicKey.KeyId = kid;
        return (rsa, signingKey, publicKey, SecurityAlgorithms.RsaSha256);
    }

    private static string? ResolvePrivateKeyPem(JwtIssuerOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PrivateKeyPem))
        {
            return options.PrivateKeyPem.Replace("\\n", "\n", StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(options.PrivateKeyPath))
        {
            string resolved = Path.IsPathRooted(options.PrivateKeyPath)
                ? options.PrivateKeyPath
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, options.PrivateKeyPath));
            if (!File.Exists(resolved))
            {
                throw new FileNotFoundException($"JwtIssuer private key PEM file not found: {resolved}", resolved);
            }

            return File.ReadAllText(resolved);
        }

        return null;
    }

    private static string ResolveKeyId(string? configuredKid, SecurityKey publicKey)
    {
        if (!string.IsNullOrWhiteSpace(configuredKid))
        {
            return configuredKid.Trim();
        }

        byte[] thumbprint = publicKey.ComputeJwkThumbprint();
        return Base64UrlEncoder.Encode(thumbprint);
    }

    private static string BuildJwksJson(SecurityKey publicKey, string signingAlgorithm)
    {
        JsonWebKey jwk = JsonWebKeyConverter.ConvertFromSecurityKey(publicKey);
        jwk.Use = "sig";
        jwk.Alg = signingAlgorithm;

        var keyPayload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["kty"] = jwk.Kty,
            ["use"] = jwk.Use,
            ["alg"] = jwk.Alg,
            ["kid"] = jwk.Kid
        };

        if (!string.IsNullOrWhiteSpace(jwk.Crv))
            keyPayload["crv"] = jwk.Crv;
        if (!string.IsNullOrWhiteSpace(jwk.X))
            keyPayload["x"] = jwk.X;
        if (!string.IsNullOrWhiteSpace(jwk.Y))
            keyPayload["y"] = jwk.Y;
        if (!string.IsNullOrWhiteSpace(jwk.N))
            keyPayload["n"] = jwk.N;
        if (!string.IsNullOrWhiteSpace(jwk.E))
            keyPayload["e"] = jwk.E;

        return JsonSerializer.Serialize(new { keys = new[] { keyPayload } });
    }
}

public sealed record IssuedJwtToken(
    string AccessToken,
    string SessionId,
    string JwtId,
    DateTime ExpiresUtc);
