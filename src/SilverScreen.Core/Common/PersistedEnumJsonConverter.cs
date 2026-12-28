using System.Text.Json;
using System.Text.Json.Serialization;

namespace SilverScreen.Core.Common;

/// <summary>Shared JSON string handling for enums with application-defined persisted labels.</summary>
public abstract class PersistedEnumJsonConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
    protected virtual TEnum DefaultValue => default;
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

/// <summary>
///     AOT-safe enum string JSON converter that falls back to <c>default(TEnum)</c> for unknown or non-string values.
/// </summary>
public sealed class StandardEnumJsonConverter<TEnum> : PersistedEnumJsonConverter<TEnum> where TEnum : struct, Enum
{
    protected override TEnum ParseValue(string? value)
    {
        return Enum.TryParse<TEnum>(value.AsSpan().Trim(), true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : default;
    }

    protected override string FormatValue(TEnum value)
    {
        return Enum.IsDefined(value) ? value.ToString() : default(TEnum).ToString();
    }
}
