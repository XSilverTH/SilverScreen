using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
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
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(15);
    private readonly IPreferencesService preferences;
    private readonly ISessionService sessionService;
    private readonly Func<VideoId, CancellationToken, Task<IPlaybackReporter>>? createReporter;
    private readonly TimeProvider clock;
    private readonly Lock _lock = new();
    private readonly HashSet<TelemetrySession> _sessions = [];
    private bool _disposed;

    public YouTubePlaybackTelemetryService(
        IPreferencesService preferences,
        ISessionService sessionService,
        IYouTubeClientProvider? clientProvider = null)
        : this(preferences, sessionService, TimeProvider.System,
            clientProvider is null ? null : async (id, token) =>
                new PlaybackReporter(await clientProvider.GetClient().Videos.GetAsync(id, token).ConfigureAwait(false)))
    {
    }

    internal YouTubePlaybackTelemetryService(
        IPreferencesService preferences,
        ISessionService sessionService,
        TimeProvider clock,
        Func<VideoId, CancellationToken, Task<IPlaybackReporter>>? createReporter)
    {
        this.preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        this.sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        this.clock = clock;
        this.createReporter = createReporter;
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

    internal interface IPlaybackReporter
    {
        Task StartAsync(CancellationToken token);
        Task ReportAsync(PlaybackPresenceState state, CancellationToken token);
    }

    private sealed class PlaybackReporter(Video video) : IPlaybackReporter
    {
        private readonly PlaybackTracker tracker = video.CreatePlaybackTracker();

        public Task StartAsync(CancellationToken token) => tracker.ReportPlaybackStartAsync(token);

        public Task ReportAsync(PlaybackPresenceState state, CancellationToken token) =>
            tracker.ReportProgressAsync(
                state.Position < TimeSpan.Zero ? TimeSpan.Zero : state.Position,
                state.Duration > TimeSpan.Zero ? state.Duration : video.Duration,
                !state.IsPaused, token);
    }

    private sealed class TelemetrySession(
        YouTubePlaybackTelemetryService owner,
        PlaybackRequest request) : IYouTubePlaybackTelemetrySession
    {
        private readonly Lock _lock = new();
        private CancellationTokenSource _consent = new();
        private PlaybackRequest _request = request;
        private int _currentIndex = -1;
        private Item? _item;
        private PlaybackPresenceState? _pending;
        private bool _workerRunning;
        private bool _disposed;

        // Only the reporting worker touches the reporter and its start state.
        private sealed class Item(VideoId videoId)
        {
            public VideoId VideoId { get; } = videoId;
            public IPlaybackReporter? Reporter;
            public bool Started;
            public long? LastReport;
            public bool LastPaused;
        }

        public void UpdateQueue(PlaybackRequest updated, int currentIndex)
        {
            ArgumentNullException.ThrowIfNull(updated);
            lock (_lock)
            {
                if (_disposed || currentIndex < 0 || currentIndex >= updated.Videos.Length) return;
                _request = updated;
                _currentIndex = currentIndex;
                if (_item is not null &&
                    (!VideoId.TryParse(updated.Videos[currentIndex].Id, out var videoId) ||
                     !_item.VideoId.Equals(videoId)))
                    ForgetItem();
            }
        }

        public void UpdateState(PlaybackPresenceState state)
        {
            if (owner.createReporter is null || !owner.IsEnabled()) return;
            lock (_lock)
            {
                if (_disposed || !owner.IsEnabled() ||
                    state.PlaylistIndex < 0 || state.PlaylistIndex >= _request.Videos.Length)
                    return;

                if (_currentIndex != state.PlaylistIndex)
                {
                    _currentIndex = state.PlaylistIndex;
                    ForgetItem();
                }

                if (!VideoId.TryParse(_request.Videos[_currentIndex].Id, out var videoId))
                    return;

                var item = _item ??= new Item(videoId);
                if (_workerRunning)
                {
                    _pending = state;
                    return;
                }

                if (!ShouldReport(item, state)) return;
                _workerRunning = true;
                _pending = state;
                _ = Task.Run(ReportPendingAsync);
            }
        }

        private bool ShouldReport(Item item, PlaybackPresenceState state) =>
            item.LastReport is not { } last
                ? !state.IsPaused
                : item.LastPaused != state.IsPaused ||
                  (!state.IsPaused && owner.clock.GetElapsedTime(last) >= ProgressInterval);

        private async Task ReportPendingAsync()
        {
            while (true)
            {
                Item item;
                PlaybackPresenceState state;
                CancellationToken token;
                lock (_lock)
                {
                    if (_disposed || _item is not { } current || _pending is not { } pending ||
                        !ShouldReport(current, pending))
                    {
                        _pending = null;
                        _workerRunning = false;
                        return;
                    }

                    item = current;
                    state = pending;
                    _pending = null;
                    token = _consent.Token;
                    item.LastReport = owner.clock.GetTimestamp();
                    item.LastPaused = state.IsPaused;
                }

                try
                {
                    if (!CanReport(item, token)) continue;
                    item.Reporter ??= await owner.createReporter!(item.VideoId, token).ConfigureAwait(false);
                    if (!CanReport(item, token)) continue;
                    if (!item.Started && !state.IsPaused)
                    {
                        await item.Reporter.StartAsync(token).ConfigureAwait(false);
                        item.Started = true;
                    }

                    if (CanReport(item, token))
                        await item.Reporter.ReportAsync(state, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception exception)
                {
                    Logger.Debug(exception, "Could not report YouTube playback progress");
                }
            }
        }

        private bool CanReport(Item item, CancellationToken token)
        {
            lock (_lock)
                return !token.IsCancellationRequested && ReferenceEquals(_item, item) && owner.IsEnabled();
        }

        private void ForgetItem()
        {
            _item = null;
            _pending = null;
        }

        public void DisableConsent()
        {
            CancellationTokenSource previous;
            lock (_lock)
            {
                if (_disposed) return;
                previous = _consent;
                _consent = new CancellationTokenSource();
                ForgetItem();
            }

            CancelAndDisposeAsync(previous).FireAndForget(Logger);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                ForgetItem();
            }

            CancelAndDisposeAsync(_consent).FireAndForget(Logger);
            owner.Remove(this);
        }

        private static async Task CancelAndDisposeAsync(CancellationTokenSource source)
        {
            using (source)
                await source.CancelAsync().ConfigureAwait(false);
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