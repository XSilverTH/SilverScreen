using SilverScreen.Core.Player;

namespace SilverScreen.Infrastructure.Player;

public sealed record MpvSubtitleTrack(long Id, string Language, string Label, bool IsSelected);

public sealed record MpvAudioTrack(
    long Id,
    string TrackId,
    string Language,
    string Label,
    bool IsSelected,
    bool IsDefault = false,
    bool IsAutoDubbed = false);

public sealed record MpvChapter(TimeSpan Start, string Title);

public sealed record MpvExternalSubtitle(string Url, string LanguageCode, string DisplayName, bool IsSelected);

public sealed record MpvExternalAudioTrack(
    string Url,
    string TrackId,
    string LanguageCode,
    string DisplayName,
    bool IsSelected,
    bool IsDefault = false,
    bool IsAutoDubbed = false);

public sealed record MpvMediaSource(
    string VideoUri,
    string? AudioUri = null,
    string? UserAgent = null,
    bool AutoSelectEmbeddedSubtitles = false,
    bool KeepOpen = true,
    bool IsLive = false,
    TimeSpan? StartPosition = null,
    bool StartPaused = false,
    double? RestoreVolume = null,
    double? RestoreSpeed = null,
    IReadOnlyList<MpvExternalSubtitle>? ExternalSubtitles = null,
    IReadOnlyList<MpvExternalAudioTrack>? ExternalAudioTracks = null);

public sealed record MpvState(
    TimeSpan Position,
    TimeSpan Duration,
    bool IsPaused,
    bool IsMuted,
    double Volume,
    double Speed,
    bool IsSeekable,
    bool HasMedia,
    bool IsLoading,
    bool IsBuffering,
    int BufferingPercent,
    bool IsLive,
    IReadOnlyList<MpvSubtitleTrack> SubtitleTracks,
    IReadOnlyList<MpvChapter> Chapters,
    bool IsEofReached = false,
    TimeSpan BufferedUntil = default,
    bool IsNetworkStream = false,
    IReadOnlyList<MpvAudioTrack>? AudioTracks = null)
{
    public IReadOnlyList<MpvAudioTrack> AudioTracks { get; init; } = AudioTracks ?? [];

    public static MpvState Idle { get; } = new(
        TimeSpan.Zero, TimeSpan.Zero, true, false, 100, 1,
        false, false, false, false, 0, false, [], [], false, TimeSpan.Zero);
}

public enum MpvEndReason
{
    Eof,
    Stop,
    Error
}

public sealed record MpvMediaEndedEventArgs(MpvEndReason Reason, string? ErrorDetail, int? HttpStatusCode);

/// <summary>
///     Single-item media playback engine abstraction backed by libmpv.
///     Knows nothing about playlists, queues, YouTube resolution, or app preferences.
/// </summary>
public interface IMpvEngine : IDisposable
{
    bool IsAvailable { get; }
    bool IsInitialized => true;
    string? AvailabilityError { get; }
    MpvState State { get; }

    event EventHandler? RenderRequested;
    event EventHandler<MpvState>? StateChanged;
    event EventHandler<MpvMediaEndedEventArgs>? MediaEnded;
    event EventHandler<string>? EngineError;
    event EventHandler<TimeSpan>? StreamDelayDetected;

    Task EnsureInitializedAsync()
    {
        return Task.CompletedTask;
    }

    void InitializeRenderer();
    long? GetNextFrameDelayMicroseconds();
    void Render(int width, int height);
    void ShutdownRenderer();

    void Load(MpvMediaSource source);
    void Stop();
    void SetPaused(bool paused);
    void TogglePause();
    void SeekRelative(double seconds);
    void SeekAbsolute(double seconds, bool exact = true);
    void StepFrame(bool forward);
    void SetVolume(double volume);
    void AdjustVolume(double delta);
    void ToggleMute();
    void SetSpeed(double speed);
    void SelectSubtitleTrack(long trackId);
    void SelectAudioTrack(long trackId);
    void SetKeepOpen(bool keepOpen);
    PlaybackStats? GetPlaybackStats(bool includeTracks = false, string? fallbackTitle = null);
}