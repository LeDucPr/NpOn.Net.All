namespace Common.Extensions.NpOn.Messaging;

/// <summary>
/// Pure CLR execution result abstraction for messaging drivers.
/// </summary>
public interface IMessagingResult
{
    bool Status { get; }
    string? ErrorMessage { get; }
    Exception? LastException { get; }
    object? RawPayload { get; }
    int Count { get; }
    long ElapsedMilliseconds { get; }
}

/// <summary>
/// Property-based messaging execution result record with parameterless constructor.
/// </summary>
public record MessagingResult : IMessagingResult
{
    public MessagingResult()
    {
    }

    public bool Status { get; set; }
    public string? ErrorMessage { get; set; }
    public Exception? LastException { get; set; }
    public object? RawPayload { get; set; }
    public int Count { get; set; }
    public long ElapsedMilliseconds { get; set; }

    public static MessagingResult Ok(object? rawPayload = null, int count = 0, long elapsedMs = 0) => new()
    {
        Status = true,
        RawPayload = rawPayload,
        Count = count,
        ElapsedMilliseconds = elapsedMs
    };

    public static MessagingResult Fail(string errorMessage, Exception? exception = null, long elapsedMs = 0) => new()
    {
        Status = false,
        ErrorMessage = errorMessage,
        LastException = exception,
        ElapsedMilliseconds = elapsedMs
    };
}

/// <summary>
/// Strongly-typed property-based messaging execution result record.
/// </summary>
public sealed record MessagingResult<T> : MessagingResult
{
    public MessagingResult()
    {
    }

    public T? Value { get; set; }
    public IReadOnlyList<T> Items { get; set; } = [];

    public static MessagingResult<T> Ok(T value, long elapsedMs = 0) => new()
    {
        Status = true,
        Value = value,
        Items = [value],
        RawPayload = value,
        Count = 1,
        ElapsedMilliseconds = elapsedMs
    };

    public static MessagingResult<T> Ok(IReadOnlyList<T> items, long elapsedMs = 0) => new()
    {
        Status = true,
        Items = items,
        Value = items.Count > 0 ? items[0] : default,
        RawPayload = items,
        Count = items.Count,
        ElapsedMilliseconds = elapsedMs
    };

    public new static MessagingResult<T> Fail(string errorMessage, Exception? exception = null, long elapsedMs = 0) => new()
    {
        Status = false,
        ErrorMessage = errorMessage,
        LastException = exception,
        ElapsedMilliseconds = elapsedMs
    };
}
