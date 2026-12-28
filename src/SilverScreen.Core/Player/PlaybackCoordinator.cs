using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Player;

/// <summary>
///     Headless coordinator that unifies the shared playback lifecycle:
///     telemetry sessions, presence pulsing, cookie file leasing, and playlist/queue synchronization.
/// </summary>
public sealed class PlaybackCoordinator(
    ICookieFileProvider? cookieFiles = null,
    IPlaybackPresenceService? playbackPresence = null,
    IYouTubePlaybackTelemetryService? playbackTelemetry = null)
    : IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<PlaybackCoordinator>();
    private readonly Dictionary<long, ActivePlayback> _activePlaybacks = [];
    private readonly Lock _lock = new();
    private bool _disposed;
    private long _latestPlaybackId;
    private long _nextPlaybackId;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var playback in _activePlaybacks.Values)
                TryDisposeTelemetry(playback.Telemetry, playback.Id, "coordinator disposed");
            _activePlaybacks.Clear();
            _latestPlaybackId = 0;
            TrySafe(() => playbackPresence?.Clear(), "clear playback presence (coordinator disposed)");
        }
    }

    public CookieFileLease? AcquireCookieFileLease()
    {
        return cookieFiles?.CreateCookieFile();
    }

    public long RegisterActivePlayback(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            if (_disposed) return 0;
            var id = ++_nextPlaybackId;
            IYouTubePlaybackTelemetrySession? telemetry = null;
            TrySafe(() => telemetry = playbackTelemetry?.Start(request), "start playback telemetry", id);
            _activePlaybacks.Add(id, new ActivePlayback(id, request, telemetry));
            _latestPlaybackId = id;
            return id;
        }
    }

    public void UpdateActivePlayback(long playbackId, PlaybackPresenceState state, string? currentVideoId = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_lock)
        {
            if (_disposed || !_activePlaybacks.TryGetValue(playbackId, out var playback)) return;

            var currentIndex = ResolveCurrentIndex(playback.Request, state.PlaylistIndex, currentVideoId);
            if (currentIndex < 0) return;

            var coherentState = state with { PlaylistIndex = currentIndex };
            playback.State = coherentState;
            TrySafe(() => playback.Telemetry?.UpdateState(coherentState), "update playback telemetry", playbackId);

            if (playbackId == _latestPlaybackId)
                TrySafe(() => playbackPresence?.SetPlaybackState(playback.Request, coherentState),
                    "set playback presence", playbackId);
        }
    }

    /// <summary>Replaces the active playback queue without losing the identity of the entry currently playing.</summary>
    public void UpdateActivePlaybackQueue(long playbackId, PlaybackRequest request, int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            if (_disposed || !_activePlaybacks.TryGetValue(playbackId, out var playback)) return;
            if (currentIndex < 0 || currentIndex >= request.Videos.Length) return;

            playback.Request = request;
            TrySafe(() => playback.Telemetry?.UpdateQueue(request, currentIndex),
                "update playback telemetry queue", playbackId);

            if (playback.State is not { } state) return;

            var coherentState = state with { PlaylistIndex = currentIndex };
            playback.State = coherentState;
            if (playbackId == _latestPlaybackId)
                TrySafe(() => playbackPresence?.SetPlaybackState(request, coherentState),
                    "set playback presence", playbackId);
        }
    }

    public void CompleteActivePlayback(long playbackId)
    {
        lock (_lock)
        {
            if (_disposed || !_activePlaybacks.Remove(playbackId, out var completedPlayback)) return;

            var wasMostRecent = playbackId == _latestPlaybackId;
            TryDisposeTelemetry(completedPlayback.Telemetry, playbackId, "playback completed");

            if (!wasMostRecent) return;

            var currentPlayback = _activePlaybacks.Values.MaxBy(static playback => playback.Id);
            _latestPlaybackId = currentPlayback?.Id ?? 0;
            if (currentPlayback?.State is { } state)
                TrySafe(() => playbackPresence?.SetPlaybackState(currentPlayback.Request, state),
                    "set playback presence", currentPlayback.Id);
            else
                TrySafe(() => playbackPresence?.Clear(), $"clear playback presence (playback {playbackId} completed)");
        }
    }

    public static VideoSummary? GetVideoAt(PlaybackRequest? request, int index)
    {
        return request is not null && index >= 0 && index < request.Videos.Length ? request.Videos[index] : null;
    }

    private static int ResolveCurrentIndex(PlaybackRequest request, int stateIndex, string? currentVideoId)
    {
        if (currentVideoId is null)
            return stateIndex >= 0 && stateIndex < request.Videos.Length ? stateIndex : -1;

        for (var index = 0; index < request.Videos.Length; index++)
            if (string.Equals(request.Videos[index].Id, currentVideoId, StringComparison.Ordinal))
                return index;

        return -1;
    }

    private static void TryDisposeTelemetry(
        IYouTubePlaybackTelemetrySession? telemetry,
        long playbackId,
        string operation)
    {
        TrySafe(() => telemetry?.Dispose(), $"dispose playback telemetry ({operation})", playbackId);
    }

    private static void TrySafe(Action action, string operation, long? playbackId = null)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            if (playbackId.HasValue)
                Logger.Warning(ex, "Failed to {Operation} for playback {PlaybackId}", operation, playbackId.Value);
            else
                Logger.Warning(ex, "Failed to {Operation}", operation);
        }
    }

    private sealed class ActivePlayback(long id, PlaybackRequest request, IYouTubePlaybackTelemetrySession? telemetry)
    {
        public long Id { get; } = id;
        public PlaybackRequest Request { get; set; } = request;
        public IYouTubePlaybackTelemetrySession? Telemetry { get; } = telemetry;
        public PlaybackPresenceState? State { get; set; }
    }
}