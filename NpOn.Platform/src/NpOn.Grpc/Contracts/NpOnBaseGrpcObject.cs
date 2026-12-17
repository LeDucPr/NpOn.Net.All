using ProtoBuf;

namespace NpOn.Grpc.Contracts;

/// <summary>
/// Base record for ReadModels mapped from gRPC or tabular results via <see cref="FieldMap"/>.
/// </summary>
[ProtoContract]
public abstract record NpOnBaseGrpcObject
{
    protected NpOnBaseGrpcObject()
    {
    }

    public abstract Dictionary<string, string>? FieldMap { get; set; }

    /// <summary>
    /// Initializes <see cref="FieldMap"/> on first use.
    /// </summary>
    public void CreateDefaultFieldMapper()
    {
        if (FieldMap is { Count: > 0 })
            throw new InvalidOperationException($"{nameof(FieldMap)} is already initialized.");
        BaseFieldMapper();
    }

    protected virtual void BaseFieldMapper()
    {
        FieldMap ??= new Dictionary<string, string>();
        FieldMapper();
    }

    protected abstract void FieldMapper();
}
