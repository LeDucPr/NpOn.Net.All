using System.ComponentModel.DataAnnotations;

namespace MicroServices.Account.Service.NpOn.AccountService.Security;

/// <summary>
/// Options controlling pure V3 asymmetric JWT issuance (<c>ES256</c> / <c>RS256</c>)
/// and JWKS endpoint metadata in <c>NpOn.AccountService</c>.
/// </summary>
public sealed record JwtIssuerOptions
{
    public const string SectionName = "JwtIssuer";

    [Required]
    public string Algorithm { get; set; } = "ES256";

    [Required]
    public string Issuer { get; set; } = "https://sso.npon.local";

    [Required]
    public string Audience { get; set; } = "npon-api";

    public string? KeyId { get; set; }

    [Range(1, 43_200)]
    public int AccessTokenExpiresMinutes { get; set; } = 15;

    [Range(5, 525_600)]
    public int RefreshTokenExpiresMinutes { get; set; } = 10_080;

    public string? PrivateKeyPem { get; set; }
    public string? PrivateKeyPath { get; set; }
    public string? PreviousPublicKeyPem { get; set; }
    public string? PreviousPrivateKeyPath { get; set; }
    public string? PreviousKeyId { get; set; }
    public bool AllowEphemeralDevKey { get; set; } = true;
}
