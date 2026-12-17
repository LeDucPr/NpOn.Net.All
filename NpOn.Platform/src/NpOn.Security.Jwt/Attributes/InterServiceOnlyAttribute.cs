namespace NpOn.Security.Jwt.Attributes;

/// <summary>
/// Marks an internal gRPC service or method as accessible only via authenticated inter-service transport
/// (JWT/HMAC, mTLS, or ServiceMesh XFCC). Forwarded end-user <c>Authorization</c> headers are ignored.
/// </summary>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class | AttributeTargets.Method)]
public sealed class InterServiceOnlyAttribute : Attribute;
