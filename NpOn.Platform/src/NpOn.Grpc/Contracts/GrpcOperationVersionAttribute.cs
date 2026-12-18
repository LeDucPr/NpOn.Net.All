namespace NpOn.Grpc.Contracts;

/// <summary>
/// Declares the contract version and deprecation lifecycle metadata for a Code-First gRPC
/// <c>[ServiceContract]</c> interface or <c>[OperationContract]</c> method to support 3-step
/// Expand-and-Contract evolution and zero-traffic deprecation gates.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Interface, AllowMultiple = false, Inherited = true)]
public sealed class GrpcOperationVersionAttribute : Attribute
{
    public GrpcOperationVersionAttribute(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        Version = version.Trim();
    }

    /// <summary>
    /// Gets the semantic contract version identifier (e.g., <c>"v1"</c>, <c>"v2"</c>).
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// Gets or sets whether this operation or service contract is deprecated and scheduled for removal
    /// in Step 3 (Contract) once traffic drops to zero.
    /// </summary>
    public bool Deprecated { get; set; }

    /// <summary>
    /// Gets or sets the replacement operation name (e.g., <c>"ExecuteV2"</c>) advertised via
    /// the <c>x-grpc-sunset-replacement</c> response header/trailer when <see cref="Deprecated"/> is <c>true</c>.
    /// </summary>
    public string? ReplacementOperation { get; set; }

    /// <summary>
    /// Gets or sets an optional planned sunset date (ISO-8601 date string, e.g., <c>"2027-03-01"</c>).
    /// </summary>
    public string? SunsetDate { get; set; }
}
