using System.Text;

namespace Common.Extensions.NpOn.Messaging;

/// <summary>
/// Pure CLR connection options contract for messaging brokers (MQTT, NATS, ZeroMQ, Kafka, RabbitMQ)
/// with zero dependency on <c>NpOn.Data</c>.
/// </summary>
public interface IMessagingConnectOptions
{
    string? ConnectionString { get; }
    string? Host { get; }
    int Port { get; }
    bool UseTls { get; }
    bool UseMutualTls { get; }
    int ConnectTimeoutSeconds { get; }
    long SessionTimeoutSeconds { get; }
    string Code { get; }

    bool IsValid();
    void Validate();
}

/// <summary>
/// Base connection configuration for messaging drivers, providing connection string,
/// host/port, TLS/mTLS, timeout, and session-expiration tracking without coupling to database abstractions.
/// </summary>
public abstract class MessagingConnectOptionsBase : IMessagingConnectOptions
{
    private DateTime _expiredConnectionUtc = DateTime.UtcNow.AddSeconds(30);
    private string? _cachedCode;

    public string? ConnectionString { get; protected set; }
    public string? Host { get; protected set; }
    public int Port { get; protected set; }
    public bool UseTls { get; protected set; }
    public bool UseMutualTls { get; protected set; }
    public string? CaCertificatePath { get; protected set; }
    public string? ClientCertificatePath { get; protected set; }
    public string? ClientCertificatePassword { get; protected set; }
    public int ConnectTimeoutSeconds { get; protected set; } = 5;
    public long SessionTimeoutSeconds { get; protected set; } = 30;
    public bool IsWaitNextTransaction { get; protected set; } = true;
    public bool IsShutdownImmediate { get; protected set; }

    public bool IsExpired => DateTime.UtcNow >= _expiredConnectionUtc;

    public virtual string Code
    {
        get
        {
            if (_cachedCode is not null)
                return _cachedCode;

            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(ConnectionString))
                sb.Append($"CS={ConnectionString};");
            if (!string.IsNullOrEmpty(Host))
                sb.Append($"H={Host};");
            if (Port > 0)
                sb.Append($"P={Port};");
            if (UseTls)
                sb.Append($"TLS={UseTls};");
            if (UseMutualTls)
                sb.Append($"MTLS={UseMutualTls};");
            if (IsShutdownImmediate)
                sb.Append($"SI={IsShutdownImmediate};");
            if (!IsWaitNextTransaction)
                sb.Append($"WNT={IsWaitNextTransaction};");

            _cachedCode = sb.ToString();
            return _cachedCode;
        }
    }

    public MessagingConnectOptionsBase SetConnectionString(string connectionString)
    {
        ConnectionString = connectionString;
        _cachedCode = null;
        return this;
    }

    public MessagingConnectOptionsBase SetSessionTimeout(long secondsTimeout = 30)
    {
        SessionTimeoutSeconds = secondsTimeout;
        ResetSessionTimeout();
        return this;
    }

    public void ResetSessionTimeout()
    {
        _expiredConnectionUtc = DateTime.UtcNow.AddSeconds(Math.Max(1, SessionTimeoutSeconds));
    }

    public virtual bool IsConnectValid() => IsValid();

    public virtual bool IsValid() =>
        !string.IsNullOrWhiteSpace(ConnectionString) || !string.IsNullOrWhiteSpace(Host);

    public virtual void Validate()
    {
        if (!IsValid())
            throw new InvalidOperationException($"{GetType().Name} configuration is invalid: ConnectionString or Host is required.");

        if (UseMutualTls)
        {
            if (!UseTls)
                throw new InvalidOperationException("mTLS requires UseTls to be enabled.");
            if (string.IsNullOrWhiteSpace(ClientCertificatePath))
                throw new InvalidOperationException("mTLS requires ClientCertificatePath.");
        }
    }
}
