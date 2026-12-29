using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Downloads;

internal sealed record PersistedLibraryIndex(int Version, LibraryEntry[] Entries);

internal sealed record PersistedDownloadQueue(int Version, DownloadJob[] Jobs);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    Converters = [typeof(EquatableArrayVideoChannelJsonConverter)])]
[JsonSerializable(typeof(PersistedLibraryIndex))]
[JsonSerializable(typeof(LibraryEntry))]
[JsonSerializable(typeof(LibraryEntry[]))]
[JsonSerializable(typeof(LibraryVideoTrack))]
[JsonSerializable(typeof(LibraryVideoTrack[]))]
[JsonSerializable(typeof(LibraryAudioTrack))]
[JsonSerializable(typeof(LibraryAudioTrack[]))]
[JsonSerializable(typeof(LibrarySubtitleTrack))]
[JsonSerializable(typeof(LibrarySubtitleTrack[]))]
[JsonSerializable(typeof(LocalPlaybackProgress))]
[JsonSerializable(typeof(LibraryBundleMetadata))]
[JsonSerializable(typeof(YouTubeVideoDetails))]
[JsonSerializable(typeof(YouTubeVideoAttribute))]
[JsonSerializable(typeof(YouTubeVideoChapter))]
[JsonSerializable(typeof(YouTubeReplayHeatmapSegment))]
[JsonSerializable(typeof(PersistedDownloadQueue))]
[JsonSerializable(typeof(DownloadJob))]
[JsonSerializable(typeof(DownloadJob[]))]
[JsonSerializable(typeof(DownloadTrackTarget))]
[JsonSerializable(typeof(DownloadTrackKind))]
[JsonSerializable(typeof(DownloadOptions))]
[JsonSerializable(typeof(VideoSummary))]
[JsonSerializable(typeof(VideoChannel))]
[JsonSerializable(typeof(EquatableArray<VideoChannel>))]
[JsonSerializable(typeof(YouTubePlaybackProgress))]
[JsonSerializable(typeof(SponsorBlockSegment))]
[JsonSerializable(typeof(SponsorBlockSegment[]))]
[JsonSerializable(typeof(DownloadDestinationKind))]
[JsonSerializable(typeof(DownloadMediaMode))]
[JsonSerializable(typeof(VideoQuality))]
[JsonSerializable(typeof(PreferredVideoCodec))]
[JsonSerializable(typeof(DownloadContainerFormat))]
[JsonSerializable(typeof(DownloadSubtitleMode))]
[JsonSerializable(typeof(SponsorBlockDownloadMode))]
[JsonSerializable(typeof(DownloadJobStatus))]
internal sealed partial class LibraryJsonContext : JsonSerializerContext;

internal sealed class EquatableArrayVideoChannelJsonConverter : EquatableArrayJsonConverter<VideoChannel>
{
    protected override JsonTypeInfo<VideoChannel> ElementTypeInfo => LibraryJsonContext.Default.VideoChannel;
}
