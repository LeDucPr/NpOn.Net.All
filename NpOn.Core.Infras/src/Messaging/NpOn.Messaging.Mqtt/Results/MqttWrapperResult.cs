using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.Messaging;
using Common.Infrastructures.NpOn.MqttExtCm.Connections;

namespace Common.Infrastructures.NpOn.MqttExtCm.Results;

/// <summary>
/// Represents an MQTT 5.0 publish, subscribe, or acknowledgment record returned in <see cref="MqttWrapperResult"/>.
/// </summary>
public sealed record MqttMessageRecord
{
    public string Topic { get; set; } = string.Empty;
    public EMqttQosLevel Qos { get; set; } = EMqttQosLevel.AtMostOnce;
    public bool Retain { get; set; }
    public string? ReasonString { get; set; }
    public int ReasonCode { get; set; }
    public byte[]? Payload { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Pure CLR messaging result for MQTT 5.0 operations (zero <c>NpOn.Data</c> coupling).
/// </summary>
public sealed record MqttWrapperResult : MessagingResult
{
    public IReadOnlyList<MqttMessageRecord> Messages { get; }

    public MqttWrapperResult()
    {
        Messages = Array.Empty<MqttMessageRecord>();
        Status = true;
        RawPayload = Messages;
        Count = 0;
    }

    public MqttWrapperResult(IReadOnlyList<MqttMessageRecord>? messages)
    {
        Messages = messages ?? Array.Empty<MqttMessageRecord>();
        Status = true;
        RawPayload = Messages;
        Count = Messages.Count;
    }

    public static MqttWrapperResult Fail(EDbError error) => new()
    {
        Status = false,
        ErrorMessage = $"MQTT execution error: {error}",
        Count = 0
    };

    public static MqttWrapperResult Fail(Exception ex) => new()
    {
        Status = false,
        ErrorMessage = ex.Message,
        LastException = ex,
        Count = 0
    };

    public new static MqttWrapperResult Fail(string errorMessage, Exception? ex = null) => new()
    {
        Status = false,
        ErrorMessage = errorMessage,
        LastException = ex,
        Count = 0
    };
}
