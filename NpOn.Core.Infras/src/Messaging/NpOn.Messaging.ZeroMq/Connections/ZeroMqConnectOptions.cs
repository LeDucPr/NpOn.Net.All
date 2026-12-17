using Common.Extensions.NpOn.CommonInternalCache.ObjectPoolings;
using Common.Extensions.NpOn.Messaging;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm.Connections;

/// <summary>
/// Pure CLR connection configuration options for NetMQ/ZeroMQ drivers.
/// </summary>
public class ZeroMqConnectOption : MessagingConnectOptionsBase
{
    public IObjectPoolStore? PoolStore { get; set; }
    public bool IsServerMode { get; set; }

    public new ZeroMqConnectOption SetConnectionString(string connectionString)
    {
        base.SetConnectionString(connectionString);
        return this;
    }

    public new ZeroMqConnectOption SetSessionTimeout(long secondsTimeout = 30)
    {
        base.SetSessionTimeout(secondsTimeout);
        return this;
    }

    public override bool IsConnectValid() => IsValid();

    public override bool IsValid() => !string.IsNullOrWhiteSpace(ConnectionString);

    public bool IsValid(string? propertyName)
    {
        if (!IsValid())
            return false;

        if (propertyName == null)
            return true;

        return propertyName switch
        {
            nameof(SetConnectionString) => !string.IsNullOrWhiteSpace(ConnectionString),
            _ => false
        };
    }
}
