using System.ComponentModel.DataAnnotations;

namespace Common.Infrastructures.NpOn.NatsExtCm;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for NATS &amp; JetStream connectivity.
/// </summary>
public sealed record NatsOptions : IValidatableObject
{
    public const string SectionName = "Messaging:Nats";

    public bool Enabled { get; set; } = true;

    public string Url { get; set; } = "nats://127.0.0.1:4222";

    public string ClientName { get; set; } = "NpOn-V3.NatsClient";

    public bool UseTls { get; set; }

    public string? CredsFilePath { get; set; }

    public string? NKeyPublic { get; set; }

    public string? NKeySeed { get; set; }

    public string? Username { get; set; }

    public string? Password { get; set; }

    public string? Token { get; set; }

    public int MaxReconnectAttempts { get; set; } = -1;

    [Range(1, 3600)]
    public int ReconnectWaitSeconds { get; set; } = 2;

    [Range(1, 300)]
    public int ConnectTimeoutSeconds { get; set; } = 5;

    public bool UseJetStream { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(Url))
        {
            yield return new ValidationResult(
                "Messaging:Nats:Url is required when NATS is enabled.",
                [nameof(Url)]);
        }
    }
}
