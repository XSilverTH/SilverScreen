using System.Collections.Immutable;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Player;

/// <summary>
///     Immutable snapshot of the queue taken at the moment playback starts: a copied
///     video list plus the start index into it.
/// </summary>
public sealed record PlaybackRequest(
    ImmutableArray<VideoSummary> Videos,
    int StartIndex = 0,
    bool IsQueuePlayback = false)
{
    /// <summary>User-facing guidance returned when there is nothing to play. Never thrown.</summary>
    public const string EmptyQueueMessage = "Add a video to the queue to start playback.";

    /// <summary>Start position clamped into the snapshot. 0 when the snapshot is empty.</summary>
    public int EffectiveStartIndex => Videos.IsDefaultOrEmpty ? 0 : Math.Clamp(StartIndex, 0, Videos.Length - 1);

    public static string? BuildWatchUrl(string videoId)
    {
        return LooksLikeYouTubeVideoId(videoId)
            ? $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}"
            : null;
    }

    public static bool LooksLikeYouTubeVideoId(string id)
    {
        return YouTubeUrlParser.IsValidVideoId(id);
    }
}