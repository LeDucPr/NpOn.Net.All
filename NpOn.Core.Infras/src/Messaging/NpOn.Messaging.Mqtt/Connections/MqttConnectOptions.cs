using System.ComponentModel.DataAnnotations;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Common.Extensions.NpOn.Messaging;
using MQTTnet.Client;
using MQTTnet.Formatter;

namespace Common.Infrastructures.NpOn.MqttExtCm.Connections;

public enum EMqttProtocolVersion : byte
{
    [Display(Name = "V311")] V311 = 4,
    [Display(Name = "V500")] V500 = 5,
}

public enum EMqttQosLevel : byte
{
    [Display(Name = "AtMostOnce")] AtMostOnce = 0,
    [Display(Name = "AtLeastOnce")] AtLeastOnce = 1,
    [Display(Name = "ExactlyOnce")] ExactlyOnce = 2,
}

public class MqttConnectOptions : MessagingConnectOptionsBase
{
    public string BrokerHost { get; private set; } = string.Empty;
    public int BrokerPort { get; private set; } = 1883;
    public string ClientId { get; private set; } = $"npon-iot-{Guid.CreateVersion7():N}";
    public string? Username { get; private set; }
    public string? Password { get; private set; }
    public bool CleanStart { get; private set; } = true;
    public uint SessionExpiryIntervalSeconds { get; private set; }
    public ushort KeepAliveSeconds { get; private set; } = 60;
    public EMqttProtocolVersion ProtocolVersion { get; private set; } = EMqttProtocolVersion.V500;

    public MqttConnectOptions SetBroker(string host, int port = 1883)
    {
        BrokerHost = host?.Trim() ?? string.Empty;
        BrokerPort = port;
        Host = BrokerHost;
        Port = BrokerPort;
        if (!string.IsNullOrWhiteSpace(BrokerHost))
            SetConnectionString($"{BrokerHost}:{BrokerPort}");
        return this;
    }

    public MqttConnectOptions SetClientId(string clientId)
    {
        if (!string.IsNullOrWhiteSpace(clientId))
            ClientId = clientId.Trim();
        return this;
    }

    public MqttConnectOptions SetCredentials(string username, string? password = null)
    {
        Username = username;
        Password = password;
        return this;
    }

    public MqttConnectOptions SetTls(bool useTls = true, string? caCertificatePath = null)
    {
        UseTls = useTls;
        CaCertificatePath = caCertificatePath;
        if (useTls && BrokerPort == 1883)
        {
            BrokerPort = 8883;
            Port = 8883;
        }

        return this;
    }

    public MqttConnectOptions SetMutualTls(
        string clientCertificatePath,
        string? clientCertificatePassword = null,
        string? caCertificatePath = null)
    {
        UseTls = true;
        UseMutualTls = true;
        ClientCertificatePath = clientCertificatePath;
        ClientCertificatePassword = clientCertificatePassword;
        if (!string.IsNullOrWhiteSpace(caCertificatePath))
            CaCertificatePath = caCertificatePath;
        if (BrokerPort == 1883)
        {
            BrokerPort = 8883;
            Port = 8883;
        }

        return this;
    }

    public MqttConnectOptions SetSessionOptions(bool cleanStart, uint sessionExpiryIntervalSeconds = 0, ushort keepAliveSeconds = 60)
    {
        CleanStart = cleanStart;
        SessionExpiryIntervalSeconds = sessionExpiryIntervalSeconds;
        KeepAliveSeconds = keepAliveSeconds;
        return this;
    }

    public MqttConnectOptions SetProtocolVersion(EMqttProtocolVersion version)
    {
        ProtocolVersion = version;
        return this;
    }

    public void ValidateMutualTlsConfig()
    {
        if (!UseMutualTls) return;
        if (!UseTls)
            throw new InvalidOperationException("mTLS requires TLS to be enabled.");
        if (string.IsNullOrWhiteSpace(ClientCertificatePath))
            throw new InvalidOperationException("mTLS requires ClientCertificatePath.");
    }

    public MqttClientOptions BuildMqttNetOptions()
    {
        if (!IsConnectValid())
            throw new InvalidOperationException("MqttConnectOptions is invalid.");

        ValidateMutualTlsConfig();

        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(BrokerHost, BrokerPort)
            .WithClientId(ClientId)
            .WithCleanSession(CleanStart)
            .WithSessionExpiryInterval(SessionExpiryIntervalSeconds)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(KeepAliveSeconds))
            .WithProtocolVersion(ProtocolVersion == EMqttProtocolVersion.V500
                ? MqttProtocolVersion.V500
                : MqttProtocolVersion.V311);

        if (!string.IsNullOrWhiteSpace(Username))
            builder = builder.WithCredentials(Username, Password);

        if (UseTls)
        {
            builder = builder.WithTlsOptions(tls =>
            {
                tls.UseTls(true);
                tls.WithSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13);
                if (UseMutualTls && !string.IsNullOrWhiteSpace(ClientCertificatePath) && File.Exists(ClientCertificatePath))
                {
                    var cert = string.IsNullOrEmpty(ClientCertificatePassword)
                        ? X509CertificateLoader.LoadPkcs12FromFile(ClientCertificatePath, null)
                        : X509CertificateLoader.LoadPkcs12FromFile(ClientCertificatePath, ClientCertificatePassword);
                    tls.WithClientCertificates([cert]);
                }
            });
        }

        return builder.Build();
    }

    public override bool IsConnectValid() => IsValid();

    public override bool IsValid()
    {
        if (string.IsNullOrWhiteSpace(BrokerHost) || BrokerPort is <= 0 or > 65535)
            return false;

        if (UseMutualTls && string.IsNullOrWhiteSpace(ClientCertificatePath))
            return false;

        return base.IsValid();
    }

    public bool IsValid(string? propertyName) => IsValid();
}
