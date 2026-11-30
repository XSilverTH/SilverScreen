using System.Text.Json;
using System.Text.Json.Serialization;

namespace SilverScreen.Core.Common;

/// <summary>Shared JSON string handling for enums with application-defined persisted labels.</summary>
public abstract class PersistedEnumJsonConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
    protected abstract TEnum DefaultValue { get; }
    protected abstract TEnum ParseValue(string? value);
    protected abstract string FormatValue(TEnum value);

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType == JsonTokenType.String ? ParseValue(reader.GetString()) : DefaultValue;
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(FormatValue(value));
    }
}
