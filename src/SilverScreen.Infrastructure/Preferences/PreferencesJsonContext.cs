using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Preferences;

/// <summary>Statically generated <see cref="JsonSerializerContext" /> for application preferences.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    Converters = [typeof(EquatableArrayStringJsonConverter), typeof(EquatableArrayDownloadPresetJsonConverter)])]
[JsonSerializable(typeof(AppPreferences))]
[JsonSerializable(typeof(ThemeMode))]
[JsonSerializable(typeof(VideoQuality))]
[JsonSerializable(typeof(PreferredVideoCodec))]
[JsonSerializable(typeof(PlaybackBackendKind))]
[JsonSerializable(typeof(PlayerShortcutBindings))]
[JsonSerializable(typeof(EquatableArray<string>))]
[JsonSerializable(typeof(DownloadPreset))]
[JsonSerializable(typeof(DownloadOptions))]
[JsonSerializable(typeof(EquatableArray<DownloadPreset>))]
[JsonSerializable(typeof(DownloadDestinationKind))]
[JsonSerializable(typeof(DownloadMediaMode))]
[JsonSerializable(typeof(DownloadContainerFormat))]
[JsonSerializable(typeof(DownloadSubtitleMode))]
[JsonSerializable(typeof(SponsorBlockDownloadMode))]
internal sealed partial class PreferencesJsonContext : JsonSerializerContext;

internal sealed class EquatableArrayDownloadPresetJsonConverter : EquatableArrayJsonConverter<DownloadPreset>
{
    protected override JsonTypeInfo<DownloadPreset> ElementTypeInfo => PreferencesJsonContext.Default.DownloadPreset;
}
