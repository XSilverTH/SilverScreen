using System.Collections.Immutable;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Player;

public enum VideoVote
{
    Dislike = -1,
    Like = 1
}

public enum YouTubeRatingState
{
    None,
    Like,
    Dislike
}

public enum ResumePromptMode
{
    None,
    Resume,
    Restart
}

public sealed record VideoEngagement(long? Likes, long? Dislikes);

public sealed record PlaybackPresenceState(
    int PlaylistIndex,
    TimeSpan Position,
    TimeSpan Duration,
    bool IsPaused,
    double Speed,
    DateTimeOffset ObservedAt)
{
    public static PlaybackPresenceState CreateInitial(DateTimeOffset observedAt)
    {
        return new PlaybackPresenceState(0, TimeSpan.Zero, TimeSpan.Zero, true, 1, observedAt);
    }
}

public sealed record PlaybackRequest(
    ImmutableArray<VideoSummary> Videos,
    int StartIndex = 0,
    bool IsQueuePlayback = false)
{
    public const string EmptyQueueMessage = "Add a video to the queue to start playback.";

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

public static class PlaybackResult
{
    public static bool IsSuccessStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;

        var s = status.Trim();
        return s.StartsWith("Opening in MPV", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("Opening embedded player", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("Playback started", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("Embedded presenter called", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("External playback called", StringComparison.OrdinalIgnoreCase);
    }
}