namespace NpOn.Grpc.Auth;

/// <summary>
/// Strongly-typed <see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> keys populated by
/// <see cref="GrpcServerAuthMiddleware"/> and consumed by downstream gRPC interceptors.
/// </summary>
public static class GrpcAuthHttpContextKeys
{
    public const string AuthMethod = "AuthMethod";
    public const string ServiceName = "ServiceName";
    public const string SpiffeId = "SpiffeId";
    public const string ClientCertSubject = "ClientCertSubject";
}
