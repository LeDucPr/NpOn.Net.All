using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace NpOn.Grpc.Auth;

/// <summary>
/// Issues and validates short-lived inter-service JWTs with time-bucketed key rotation.
/// </summary>
public interface IInterServiceTokenService
{
    string GenerateToken(string serviceName, string? additionalData = null);
    bool ValidateToken(string token, out ClaimsPrincipal? principal);
}

/// <summary>
/// Default HMAC-SHA256 inter-service token issuer and validator using thread-safe singleton <see cref="JsonWebTokenHandler"/>.
/// </summary>
public sealed class InterServiceTokenService : IInterServiceTokenService
{
    public const string DefaultDevPlaceholderSecret = "NpOn-InterService-Secret-Key-2024-Change-In-Production";

    private static readonly JsonWebTokenHandler TokenHandler = new();

    private readonly string _baseSecretKey;
    private readonly TimeSpan _tokenLifetime;
    private readonly TimeSpan _keyRotationPeriod;
    private readonly Lock _lock = new();
    private DateTime _currentKeyRotationTime;
    private string _currentSigningKey;

    public InterServiceTokenService(
        string baseSecretKey,
        TimeSpan? tokenLifetime = null,
        TimeSpan? keyRotationPeriod = null)
    {
        bool isProduction = string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            "Production",
            StringComparison.OrdinalIgnoreCase);

        if (isProduction &&
            (string.IsNullOrWhiteSpace(baseSecretKey) ||
             string.Equals(baseSecretKey.Trim(), DefaultDevPlaceholderSecret, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "InterService:Jwt:SecretKey must be explicitly configured with a non-default secret in Production environment.");
        }

        _baseSecretKey = string.IsNullOrWhiteSpace(baseSecretKey)
            ? DefaultDevPlaceholderSecret
            : baseSecretKey;
        _tokenLifetime = tokenLifetime.HasValue && tokenLifetime.Value > TimeSpan.Zero
            ? tokenLifetime.Value
            : TimeSpan.FromHours(1);
        _keyRotationPeriod = keyRotationPeriod.HasValue && keyRotationPeriod.Value > TimeSpan.Zero
            ? keyRotationPeriod.Value
            : TimeSpan.FromHours(6);
        _currentKeyRotationTime = DateTime.UtcNow;
        _currentSigningKey = GenerateTimeBasedKey(_currentKeyRotationTime);
    }

    private string GenerateTimeBasedKey(DateTime timestamp)
    {
        long timeBucket = new DateTimeOffset(timestamp).ToUnixTimeSeconds() / (long)_keyRotationPeriod.TotalSeconds;
        string combined = $"{_baseSecretKey}_{timeBucket}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(combined));
        return Convert.ToBase64String(hash);
    }

    private void EnsureKeyRotation()
    {
        lock (_lock)
        {
            DateTime now = DateTime.UtcNow;
            if (now - _currentKeyRotationTime >= _keyRotationPeriod)
            {
                _currentKeyRotationTime = now;
                _currentSigningKey = GenerateTimeBasedKey(now);
            }
        }
    }

    public string GenerateToken(string serviceName, string? additionalData = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        EnsureKeyRotation();

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_currentSigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new Dictionary<string, object>
        {
            ["service_name"] = serviceName,
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            ["key_rotation_time"] = _currentKeyRotationTime.ToUniversalTime().ToString(CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrEmpty(additionalData))
        {
            claims["additional_data"] = additionalData;
        }

        DateTime utcNow = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Claims = claims,
            IssuedAt = utcNow,
            NotBefore = utcNow,
            Expires = utcNow.Add(_tokenLifetime),
            SigningCredentials = credentials
        };

        return TokenHandler.CreateToken(descriptor);
    }

    public bool ValidateToken(string token, out ClaimsPrincipal? principal)
    {
        principal = null;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        try
        {
            EnsureKeyRotation();
            byte[] key = Encoding.UTF8.GetBytes(_currentSigningKey);
            byte[] previousKey = Encoding.UTF8.GetBytes(GenerateTimeBasedKey(_currentKeyRotationTime.Subtract(_keyRotationPeriod)));
            byte[] nextKey = Encoding.UTF8.GetBytes(GenerateTimeBasedKey(_currentKeyRotationTime.Add(_keyRotationPeriod)));

            var validationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys =
                [
                    new SymmetricSecurityKey(key),
                    new SymmetricSecurityKey(previousKey),
                    new SymmetricSecurityKey(nextKey)
                ],
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30)
            };

            TokenValidationResult result = TokenHandler.ValidateTokenAsync(token, validationParameters)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();

            if (!result.IsValid || result.ClaimsIdentity is null)
            {
                return false;
            }

            principal = new ClaimsPrincipal(result.ClaimsIdentity);
            return true;
        }
        catch
        {
            principal = null;
            return false;
        }
    }
}
