using System.ComponentModel.DataAnnotations;

namespace Common.Infrastructures.NpOn.RabbitMqExtMs;

/// <summary>
/// Strongly-typed <c>IOptions&lt;T&gt;</c> configuration record for RabbitMQ messaging.
/// </summary>
public sealed record RabbitMqOptions : IValidatableObject
{
    public const string SectionName = "Messaging:RabbitMq";

    public bool Enabled { get; set; } = true;

    public string ConnectionString { get; set; } = "amqp://guest:guest@localhost:5672/";

    public string ExchangeName { get; set; } = "npon.events";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Messaging:RabbitMq:ConnectionString is required when RabbitMQ is enabled.",
                [nameof(ConnectionString)]);
        }
    }
}
