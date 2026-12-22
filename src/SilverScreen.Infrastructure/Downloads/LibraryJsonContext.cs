using System.Text.Json;
using System.Text.Json.Serialization;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Downloads;

internal sealed record PersistedLibraryIndex(int Version, LibraryEntry[] Entries);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    Converters = [typeof(EquatableArrayVideoChannelJsonConverter)])]
[JsonSerializable(typeof(PersistedLibraryIndex))]
[JsonSerializable(typeof(LibraryEntry))]
[JsonSerializable(typeof(LibraryEntry[]))]
[JsonSerializable(typeof(VideoSummary))]
[JsonSerializable(typeof(VideoChannel))]
[JsonSerializable(typeof(EquatableArray<VideoChannel>))]
[JsonSerializable(typeof(YouTubePlaybackProgress))]
[JsonSerializable(typeof(SponsorBlockSegment))]
[JsonSerializable(typeof(SponsorBlockSegment[]))]
[JsonSerializable(typeof(DownloadMediaMode))]
[JsonSerializable(typeof(VideoQuality))]
[JsonSerializable(typeof(DownloadSubtitleMode))]
internal sealed partial class LibraryJsonContext : JsonSerializerContext;

internal sealed class EquatableArrayVideoChannelJsonConverter : JsonConverter<EquatableArray<VideoChannel>>
{
    public override EquatableArray<VideoChannel> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return EquatableArray<VideoChannel>.Empty;

        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException($"Expected StartArray token, got {reader.TokenType}");

        var list = new List<VideoChannel>();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.EndArray:
                    return list.Count == 0
                        ? EquatableArray<VideoChannel>.Empty
                        : new EquatableArray<VideoChannel>([.. list]);
                case JsonTokenType.Null:
                    continue;
            }

            var item = JsonSerializer.Deserialize(ref reader, LibraryJsonContext.Default.VideoChannel);
            if (item is not null)
                list.Add(item);
        }

        throw new JsonException("Expected EndArray token, but reached end of input");
    }

    public override void Write(
        Utf8JsonWriter writer,
        EquatableArray<VideoChannel> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value.AsSpan())
            JsonSerializer.Serialize(writer, item, LibraryJsonContext.Default.VideoChannel);
        writer.WriteEndArray();
    }
}