using System.ComponentModel.DataAnnotations;
using Common.Infrastructures.NpOn.MqttExtCm.Connections;

namespace Common.Infrastructures.NpOn.MqttExtCm;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for MQTT 5.0 broker connectivity.
/// </summary>
public sealed record MqttOptions : IValidatableObject
{
    public const string SectionName = "Messaging:Mqtt";

    public bool Enabled { get; set; } = true;

    public string BrokerHost { get; set; } = "localhost";

    [Range(1, 65535)]
    public int BrokerPort { get; set; } = 1883;

    public string? ClientId { get; set; }

    public string? Username { get; set; }

    public string? Password { get; set; }

    public bool UseTls { get; set; }

    public bool UseMutualTls { get; set; }

    public string? CaCertificatePath { get; set; }

    public string? ClientCertificatePath { get; set; }

    public string? ClientCertificatePassword { get; set; }

    public bool CleanStart { get; set; } = true;

    public uint SessionExpiryIntervalSeconds { get; set; }

    public ushort KeepAliveSeconds { get; set; } = 60;

    public EMqttProtocolVersion ProtocolVersion { get; set; } = EMqttProtocolVersion.V500;

    public EMqttQosLevel DefaultQos { get; set; } = EMqttQosLevel.AtLeastOnce;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(BrokerHost))
        {
            yield return new ValidationResult(
                "Messaging:Mqtt:BrokerHost is required when MQTT is enabled.",
                [nameof(BrokerHost)]);
        }

        if (UseMutualTls)
        {
            if (!UseTls)
            {
                yield return new ValidationResult(
                    "Messaging:Mqtt:UseTls must be true when UseMutualTls is enabled.",
                    [nameof(UseTls), nameof(UseMutualTls)]);
            }

            if (string.IsNullOrWhiteSpace(ClientCertificatePath))
            {
                yield return new ValidationResult(
                    "Messaging:Mqtt:ClientCertificatePath is required when UseMutualTls is enabled.",
                    [nameof(ClientCertificatePath)]);
            }
        }
    }
}
