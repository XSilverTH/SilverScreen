using SilverScreen.Core.Preferences;

namespace SilverScreen.Core.Downloads;

/// <summary>
///     Complete set of user-configurable options for a YouTube download or saved preset.
/// </summary>
public sealed record DownloadOptions
{
    public DownloadDestinationKind DestinationKind { get; init; } = DownloadDestinationKind.Library;
    public string? CustomFolderPath { get; init; }
    public DownloadMediaMode MediaMode { get; init; } = DownloadMediaMode.VideoAndAudio;
    public VideoQuality Quality { get; init; } = VideoQuality.Best;
    public PreferredVideoCodec PreferredCodec { get; init; } = PreferredVideoCodec.Any;
    public DownloadContainerFormat Container { get; init; } = DownloadContainerFormat.Auto;
    public DownloadSubtitleMode SubtitleMode { get; init; } = DownloadSubtitleMode.None;
    public string SubtitleLanguage { get; init; } = string.Empty;
    public bool StyledSubtitles { get; init; } = true;
    public bool EmbedMetadata { get; init; } = true;
    public bool EmbedThumbnail { get; init; } = true;
    public SponsorBlockDownloadMode SponsorBlockMode { get; init; } = SponsorBlockDownloadMode.MarkAsChapters;

    /// <summary>Optional explicit quality labels selected interactively (e.g. ["1080p", "720p"]).</summary>
    public string[]? SelectedQualities { get; init; }

    /// <summary>Optional explicit audio track IDs / canonical keys selected interactively.</summary>
    public string[]? SelectedAudioTrackIds { get; init; }

    /// <summary>Optional explicit subtitle canonical keys selected interactively (e.g. ["en:manual", "ja:manual"]).</summary>
    public string[]? SelectedSubtitleKeys { get; init; }

    public bool RequiresMkvContainer =>
        DestinationKind == DownloadDestinationKind.CustomFolder &&
        MediaMode == DownloadMediaMode.VideoAndAudio &&
        ((SubtitleMode == DownloadSubtitleMode.Embedded && StyledSubtitles) ||
         SelectedAudioTrackIds is { Length: > 1 });

    public DownloadOptions Normalized()
    {
        var normalizedContainer = Container.NormalizeForMode(MediaMode);
        if (DestinationKind == DownloadDestinationKind.CustomFolder &&
            MediaMode == DownloadMediaMode.VideoAndAudio &&
            RequiresMkvContainer &&
            normalizedContainer is DownloadContainerFormat.Mp4 or DownloadContainerFormat.Webm)
        {
            normalizedContainer = DownloadContainerFormat.Mkv;
        }

        return this with
        {
            CustomFolderPath = DestinationKind == DownloadDestinationKind.CustomFolder
                ? CustomFolderPath?.Trim()
                : null,
            Container = normalizedContainer,
            SubtitleLanguage = SubtitleLanguage?.Trim() ?? string.Empty,
            SelectedQualities = NormalizeStringArray(SelectedQualities),
            SelectedAudioTrackIds = NormalizeStringArray(SelectedAudioTrackIds),
            SelectedSubtitleKeys = NormalizeStringArray(SelectedSubtitleKeys)
        };
    }

    public string ResolveTargetDirectory(string libraryDirectory)
    {
        return DestinationKind == DownloadDestinationKind.CustomFolder &&
               !string.IsNullOrWhiteSpace(CustomFolderPath)
            ? CustomFolderPath.Trim()
            : libraryDirectory;
    }

    public string FormatSummary()
    {
        var parts = new List<string>(6)
        {
            DestinationKind == DownloadDestinationKind.Library
                ? "Library"
                : string.IsNullOrWhiteSpace(CustomFolderPath)
                    ? "Custom folder"
                    : Path.GetFileName(
                            CustomFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is
                        { Length: > 0 } dirName
                        ? dirName
                        : CustomFolderPath
        };

        if (MediaMode == DownloadMediaMode.AudioOnly)
        {
            parts.Add("Audio");
        }
        else if (SelectedQualities is { Length: > 0 })
        {
            parts.Add(string.Join(", ", SelectedQualities));
        }
        else
        {
            parts.Add(Quality.ToPersistedString());
            if (PreferredCodec != PreferredVideoCodec.Any)
                parts.Add(PreferredCodec.ToPersistedString());
        }

        if (DestinationKind == DownloadDestinationKind.CustomFolder)
        {
            var normalizedContainer = Container.NormalizeForMode(MediaMode);
            if (normalizedContainer != DownloadContainerFormat.Auto)
                parts.Add(normalizedContainer.ToDisplayString());
        }

        if (SelectedSubtitleKeys is { Length: > 0 })
        {
            parts.Add(StyledSubtitles
                ? $"{SelectedSubtitleKeys.Length} styled sub(s)"
                : $"{SelectedSubtitleKeys.Length} sub(s)");
        }
        else if (SubtitleMode != DownloadSubtitleMode.None)
        {
            var styleLabel = StyledSubtitles ? "styled" : "plain";
            parts.Add(SubtitleMode == DownloadSubtitleMode.Embedded
                ? $"Embedded {styleLabel} subs"
                : $"Sidecar {styleLabel} subs");
        }

        if (DestinationKind == DownloadDestinationKind.CustomFolder)
            parts.Add(SponsorBlockMode switch
            {
                SponsorBlockDownloadMode.MarkAsChapters => "SB chapters",
                SponsorBlockDownloadMode.Strip => "SB strip",
                _ => "SB off"
            });

        return string.Join(" · ", parts);
    }

    private static string[]? NormalizeStringArray(string[]? values)
    {
        if (values is not { Length: > 0 })
            return null;

        var cleaned = values
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return cleaned.Length > 0 ? cleaned : null;
    }
}

/// <summary>
///     Named download configuration saved by the user for one-click or menu access.
/// </summary>
public sealed record DownloadPreset(
    string Id,
    string Name,
    DownloadOptions Options);
