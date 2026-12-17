using System.Text.Json;
using System.Text.Json.Serialization;

namespace NpOn.Hosting.AspNetCore;

/// <summary>
/// JSON converter normalizing <see cref="Guid.Empty"/> to <see langword="null"/> for nullable GUID DTO properties.
/// </summary>
public sealed class GuidEmptyAsNullConverter : JsonConverter<Guid?>
{
    public override Guid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        if (reader.TokenType == JsonTokenType.String)
        {
            string? str = reader.GetString();
            return Guid.TryParse(str, out Guid g) && g != Guid.Empty ? g : null;
        }

        Guid parsed = reader.GetGuid();
        return parsed == Guid.Empty ? null : parsed;
    }

    public override void Write(Utf8JsonWriter writer, Guid? value, JsonSerializerOptions options)
    {
        if (!value.HasValue || value.Value == Guid.Empty)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(value.Value);
    }
}
