using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.NatsExtCm.Results;

/// <summary>
/// Represents a NATS JetStream, KV, or ObjectStore message record returned in <see cref="NatsWrapperResult"/>.
/// </summary>
public sealed record NatsMessageRecord
{
    public string Subject { get; set; } = string.Empty;
    public string? Stream { get; set; }
    public ulong Sequence { get; set; }
    public string? Key { get; set; }
    public byte[]? Payload { get; set; }
    public bool Duplicate { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Pure CLR messaging result for NATS / JetStream operations (zero <c>NpOn.Data</c> coupling).
/// </summary>
public sealed record NatsWrapperResult : MessagingResult
{
    public IReadOnlyList<NatsMessageRecord> Records { get; }
    public byte[]? Payload { get; }

    public NatsWrapperResult()
    {
        Records = Array.Empty<NatsMessageRecord>();
        Status = true;
        RawPayload = Records;
        Count = 0;
    }

    public NatsWrapperResult(IReadOnlyList<NatsMessageRecord>? records, byte[]? payload = null)
    {
        Records = records ?? Array.Empty<NatsMessageRecord>();
        Payload = payload ?? (Records.Count == 1 ? Records[0].Payload : null);
        Status = true;
        RawPayload = Payload ?? (object)Records;
        Count = Records.Count;
    }

    public static NatsWrapperResult Fail(EDbError error) => new()
    {
        Status = false,
        ErrorMessage = $"NATS execution error: {error}",
        Count = 0
    };

    public static NatsWrapperResult Fail(Exception ex) => new()
    {
        Status = false,
        ErrorMessage = ex.Message,
        LastException = ex,
        Count = 0
    };

    public new static NatsWrapperResult Fail(string errorMessage, Exception? ex = null) => new()
    {
        Status = false,
        ErrorMessage = errorMessage,
        LastException = ex,
        Count = 0
    };
}
