using System.ComponentModel.DataAnnotations;
using Common.Extensions.NpOn.CommonEnums.AppConfigEnums;

namespace Common.Infrastructures.NpOn.ZeroMqExtCm;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for NetMQ/ZeroMQ messaging.
/// </summary>
public sealed record ZeroMqOptions : IValidatableObject
{
    public const string SectionName = "Messaging:ZeroMq";

    public bool Enabled { get; set; } = true;

    public string ConnectionString { get; set; } = "tcp://127.0.0.1:5555";

    public bool IsServerMode { get; set; }

    [Range(1, 1024)]
    public int PoolSize { get; set; } = 1;

    public Type[]? HandlerTypes { get; set; }

    public EUrlConfiguration[]? TargetClientUrls { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Messaging:ZeroMq:ConnectionString is required when ZeroMQ is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
