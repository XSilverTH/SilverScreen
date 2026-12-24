using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;

namespace SilverScreen.Player;

/// <summary>
///     Immutable snapshot of the active embedded playback session for shell now-playing surfaces.
/// </summary>
public sealed record NowPlayingSnapshot(
    VideoSummary? Video,
    bool HasMedia,
    bool IsPaused,
    bool IsEnded,
    bool IsBuffering,
    bool IsLive,
    TimeSpan Position,
    TimeSpan Duration,
    bool CanGoNext)
{
    public static NowPlayingSnapshot Empty { get; } = new(
        null, false, true, false, false, false, TimeSpan.Zero, TimeSpan.Zero, false);

    public double ProgressFraction =>
        !IsLive && Duration > TimeSpan.Zero
            ? Math.Clamp(Position.TotalSeconds / Duration.TotalSeconds, 0.0, 1.0)
            : 0.0;
}

/// <summary>
///     Extended playback interface exposing embedded player media presence and playback state.
/// </summary>
public interface IPlaybackModeRoutingService : IPlaybackService
{
    bool HasMedia { get; }
    bool IsPaused { get; }
    bool IsEnded { get; }
    NowPlayingSnapshot NowPlaying { get; }
    Task TogglePauseAsync();
    Task NextAsync();
    Task StopAsync();
    event EventHandler? PlaybackStateChanged;
}