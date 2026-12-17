namespace NpOn.Grpc.Auth;

/// <summary>
/// Well-known gRPC metadata and inter-service authentication header names.
/// </summary>
public static class DefaultHeaderConstant
{
    public const string GrpcInternalCallerUserName = "caller-npon-user";
    public const string GrpcInternalCallerMachineName = "caller-npon-machine";
    public const string GrpcInternalCallerOsVersion = "caller-npon-os";
    public const string GrpcInternalCallerSessionCode = "caller-npon-ss";
    public static readonly string GrpcInternalCallerSessionCodeDefaultValue = string.Empty;

    public const string GrpcInterServiceAuthToken = "x-inter-service-token";
    public const string GrpcInterServiceServiceName = "x-service-name";
    public const string GrpcForwardedClientCert = "x-forwarded-client-cert";
    public const string RawRemoteIpContextItemKey = "__NpOn_RawRemoteIp";
}

/// <summary>
/// Marker contract for transport header configuration providers.
/// </summary>
public interface IHeaderConfig;

/// <summary>
/// Typed transport header configuration supporting key replacement and baseline entry inspection.
/// </summary>
public interface IHeaderConfig<out TMetadata, TEntry> : IHeaderConfig
{
    void Replace(string key, string value);
    TMetadata? GetHeader();
    List<TEntry>? GetAllEntries();
}
