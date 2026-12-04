using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.ValueTypes;
using YoutubeAPI.Models.Videos;

namespace SilverScreen.Infrastructure.Player;

/// <summary>Reports real player lifecycle and progress through YoutubeAPI's playback tracker.</summary>
public sealed class YouTubePlaybackTelemetryService : IYouTubePlaybackTelemetryService
{
    private static readonly ILogger Logger = Log.ForContext<YouTubePlaybackTelemetryService>();
    private readonly IPreferencesService preferences;
    private readonly ISessionService sessionService;
    private readonly IYouTubeClientProvider? clientProvider;
    private readonly Lock _lock = new();
    private readonly HashSet<TelemetrySession> _sessions = [];
    private bool _disposed;

    public YouTubePlaybackTelemetryService(
        IPreferencesService preferences,
        ISessionService sessionService,
        IYouTubeClientProvider? clientProvider = null)
    {
        this.preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        this.sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        this.clientProvider = clientProvider;
        preferences.PreferencesChanged += OnPreferencesChanged;
        sessionService.SessionChanged += OnSessionChanged;
    }

    public IYouTubePlaybackTelemetrySession Start(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            if (_disposed) return NoopTelemetrySession.Instance;
            var session = new TelemetrySession(this, request);
            _sessions.Add(session);
            return session;
        }
    }

    public void Dispose()
    {
        TelemetrySession[] sessions;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            sessions = [.. _sessions];
            _sessions.Clear();
        }

        preferences.PreferencesChanged -= OnPreferencesChanged;
        sessionService.SessionChanged -= OnSessionChanged;
        foreach (var session in sessions) session.Dispose();
    }

    private bool IsEnabled() =>
        preferences.GetPreferences() is { YouTubePlaybackTelemetryEnabled: true, MarkWatchedVideos: false };

    private void OnPreferencesChanged(object? sender, AppPreferences value)
    {
        if (value is { YouTubePlaybackTelemetryEnabled: true, MarkWatchedVideos: false }) return;
        TelemetrySession[] sessions;
        lock (_lock) sessions = [.. _sessions];
        foreach (var session in sessions) session.DisableConsent();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        TelemetrySession[] sessions;
        lock (_lock)
        {
            sessions = [.. _sessions];
            _sessions.Clear();
        }
        foreach (var session in sessions) session.Dispose();
    }

    private void Remove(TelemetrySession session)
    {
        lock (_lock) _sessions.Remove(session);
    }

    private sealed class TelemetrySession(
        YouTubePlaybackTelemetryService owner,
        PlaybackRequest request) : IYouTubePlaybackTelemetrySession
    {
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _cancellation = new();
        private PlaybackRequest _request = request;
        private int _currentIndex = -1;
        private Video? _video;
        private PlaybackTracker? _tracker;
        private Task _tail = Task.CompletedTask;
        private bool _started;
        private bool _disposed;

        public void UpdateQueue(PlaybackRequest updated, int currentIndex)
        {
            ArgumentNullException.ThrowIfNull(updated);
            lock (_lock)
            {
                if (_disposed || currentIndex < 0 || currentIndex >= updated.Videos.Length) return;
                _request = updated;
                if (_currentIndex != currentIndex)
                {
                    _currentIndex = currentIndex;
                    _video = null;
                    _tracker = null;
                    _started = false;
                }
            }
        }

        public void UpdateState(PlaybackPresenceState state)
        {
            if (!owner.IsEnabled() || !VideoId.TryParse(GetVideoId(state.PlaylistIndex), out var videoId)) return;
            lock (_lock)
            {
                if (_disposed) return;
                if (_currentIndex != state.PlaylistIndex)
                {
                    _currentIndex = state.PlaylistIndex;
                    _video = null;
                    _tracker = null;
                    _started = false;
                }
                _tail = ReportAsync(_tail, videoId, state, _cancellation.Token);
            }
        }

        private string? GetVideoId(int index)
        {
            lock (_lock)
                return index >= 0 && index < _request.Videos.Length ? _request.Videos[index].Id : null;
        }

        private async Task ReportAsync(Task previous, VideoId videoId, PlaybackPresenceState state, CancellationToken token)
        {
            try
            {
                await previous.ConfigureAwait(false);
                if (token.IsCancellationRequested || !owner.IsEnabled() || owner.clientProvider is null) return;
                if (_tracker is null)
                {
                    _video = await owner.clientProvider.GetClient().Videos.GetAsync(videoId, token).ConfigureAwait(false);
                    _tracker = _video.CreatePlaybackTracker();
                }

                var position = state.Position < TimeSpan.Zero ? TimeSpan.Zero : state.Position;
                var duration = state.Duration > TimeSpan.Zero ? state.Duration : _video?.Duration;
                if (!_started && !state.IsPaused)
                {
                    await _tracker.ReportPlaybackStartAsync(token).ConfigureAwait(false);
                    _started = true;
                }
                await _tracker.ReportProgressAsync(position, duration, !state.IsPaused, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Logger.Debug(exception, "Could not report YouTube playback progress");
            }
        }

        public void DisableConsent()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _cancellation.Cancel();
                _video = null;
                _tracker = null;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _cancellation.Cancel();
            }
            _cancellation.Dispose();
            owner.Remove(this);
        }
    }

    private sealed class NoopTelemetrySession : IYouTubePlaybackTelemetrySession
    {
        public static NoopTelemetrySession Instance { get; } = new();
        public void UpdateQueue(PlaybackRequest request, int currentIndex) { }
        public void UpdateState(PlaybackPresenceState state) { }
        public void Dispose() { }
    }
}