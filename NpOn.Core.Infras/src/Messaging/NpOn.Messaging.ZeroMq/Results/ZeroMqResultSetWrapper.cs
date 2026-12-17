using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.Results;

/// <summary>
/// Pure CLR pooled messaging result for NetMQ/ZeroMQ operations (zero <c>NpOn.Data</c> coupling).
/// </summary>
public record ZeroMqResultSetWrapper : MessagingResult, IDisposable
{
    public string? Payload { get; private set; }

    // Delegate to return this object to the pool
    public Action<ZeroMqResultSetWrapper>? ReturnToPool { get; set; }

    public ZeroMqResultSetWrapper()
    {
    }

    public ZeroMqResultSetWrapper(string payload)
    {
        Init(payload);
    }

    public ZeroMqResultSetWrapper Init(string payload)
    {
        Payload = payload;
        RawPayload = payload;
        Count = 1;
        Status = true;
        ErrorMessage = null;
        LastException = null;
        return this;
    }

    public ZeroMqResultSetWrapper SetSuccess()
    {
        Status = true;
        ErrorMessage = null;
        LastException = null;
        return this;
    }

    public ZeroMqResultSetWrapper SetFail(EDbError error)
    {
        Status = false;
        ErrorMessage = $"ZeroMQ execution error: {error}";
        Count = 0;
        return this;
    }

    public ZeroMqResultSetWrapper SetFail(Exception ex)
    {
        Status = false;
        ErrorMessage = ex.Message;
        LastException = ex;
        Count = 0;
        return this;
    }

    public void Reset()
    {
        Payload = null;
        RawPayload = null;
        Count = 0;
        Status = false;
        ErrorMessage = null;
        LastException = null;
        ElapsedMilliseconds = 0;
    }

    public void Dispose()
    {
        ReturnToPool?.Invoke(this);
        GC.SuppressFinalize(this);
    }
}
