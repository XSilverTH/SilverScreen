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
    private readonly TimeProvider _clock;
    private readonly Func<VideoId, CancellationToken, Task<IPlaybackReporter>>? _createReporter;
    private readonly Lock _lock = new();
    private readonly IPreferencesService _preferences;
    private readonly ISessionService _sessionService;
    private readonly HashSet<TelemetrySession> _sessions = [];
    private readonly IWatchHistoryPauseState? _watchHistoryPause;
    private bool _disposed;

    public YouTubePlaybackTelemetryService(
        IPreferencesService preferences,
        ISessionService sessionService,
        IYouTubeClientProvider? clientProvider = null,
        IWatchHistoryPauseState? watchHistoryPause = null)
        : this(preferences, sessionService, TimeProvider.System,
            clientProvider is null
                ? null
                : async (id, token) =>
                    new PlaybackReporter(await clientProvider.GetClient().Videos.GetAsync(id, token)
                        .ConfigureAwait(false)),
            watchHistoryPause)
    {
    }

    internal YouTubePlaybackTelemetryService(
        IPreferencesService preferences,
        ISessionService sessionService,
        TimeProvider clock,
        Func<VideoId, CancellationToken, Task<IPlaybackReporter>>? createReporter,
        IWatchHistoryPauseState? watchHistoryPause = null)
    {
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _clock = clock;
        _createReporter = createReporter;
        _watchHistoryPause = watchHistoryPause;
        preferences.PreferencesChanged += OnPreferencesChanged;
        sessionService.SessionChanged += OnSessionChanged;
        if (_watchHistoryPause is not null)
            _watchHistoryPause.Changed += OnWatchHistoryPauseChanged;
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
        }

        _preferences.PreferencesChanged -= OnPreferencesChanged;
        _sessionService.SessionChanged -= OnSessionChanged;
        if (_watchHistoryPause is not null)
            _watchHistoryPause.Changed -= OnWatchHistoryPauseChanged;
        foreach (var session in sessions) session.Cancel();
    }


    private bool IsEnabled()
    {
        return _preferences.GetPreferences().YouTubePlaybackTelemetryEnabled
               && (_watchHistoryPause is null || !_watchHistoryPause.IsPaused);
    }

    private void OnPreferencesChanged(object? sender, AppPreferences value)
    {
        if (value.YouTubePlaybackTelemetryEnabled) return;
        DisableConsentOnAllSessions();
    }

    private void OnWatchHistoryPauseChanged(object? sender, EventArgs e)
    {
        if (_watchHistoryPause is not { IsPaused: true }) return;
        DisableConsentOnAllSessions();
    }

    private void DisableConsentOnAllSessions()
    {
        ForEachSession(static session => session.DisableConsent());
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        ForEachSession(static session => session.Cancel());
    }

    private void ForEachSession(Action<TelemetrySession> action)
    {
        TelemetrySession[] sessions;
        lock (_lock)
        {
            sessions = [.. _sessions];
        }

        foreach (var session in sessions)
            action(session);
    }

    private void Remove(TelemetrySession session)
    {
        lock (_lock)
        {
            _sessions.Remove(session);
        }
    }

    internal interface IPlaybackReporter
    {
        Task StartAsync(CancellationToken token);
        Task ReportAsync(PlaybackPresenceState state, CancellationToken token);
    }

    private sealed class PlaybackReporter(Video video) : IPlaybackReporter
    {
        private readonly PlaybackTracker _tracker = video.CreatePlaybackTracker();

        public Task StartAsync(CancellationToken token)
        {
            return _tracker.ReportPlaybackStartAsync(token);
        }

        public Task ReportAsync(PlaybackPresenceState state, CancellationToken token)
        {
            return _tracker.ReportProgressAsync(
                state.Position < TimeSpan.Zero ? TimeSpan.Zero : state.Position,
                state.Duration > TimeSpan.Zero ? state.Duration : video.Duration,
                !state.IsPaused, token);
        }
    }

    private sealed class TelemetrySession(
        YouTubePlaybackTelemetryService owner,
        PlaybackRequest request) : IYouTubePlaybackTelemetrySession
    {
        private readonly Lock _lock = new();
        private bool _completing;
        private CancellationTokenSource _consent = new();
        private int _currentIndex = -1;
        private bool _disposed;
        private Item? _item;
        private PlaybackRequest _request = request;

        public void UpdateQueue(PlaybackRequest updated, int currentIndex)
        {
            ArgumentNullException.ThrowIfNull(updated);
            lock (_lock)
            {
                if (_disposed || _completing || currentIndex < 0 || currentIndex >= updated.Videos.Length) return;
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
            if (owner._createReporter is null || !owner.IsEnabled()) return;
            lock (_lock)
            {
                if (_disposed || _completing || !owner.IsEnabled() ||
                    state.PlaylistIndex < 0 || state.PlaylistIndex >= _request.Videos.Length)
                    return;

                if (_currentIndex != state.PlaylistIndex)
                {
                    _currentIndex = state.PlaylistIndex;
                    ForgetItem();
                }

                if (!VideoId.TryParse(_request.Videos[_currentIndex].Id, out var videoId))
                    return;

                var item = _item ??= new Item(videoId, _consent.Token);
                item.Latest = state;
                if (item.WorkerRunning)
                {
                    item.Pending = state;
                    return;
                }

                if (!ShouldReport(item, state)) return;
                item.WorkerRunning = true;
                item.Pending = state;
                _ = Task.Run(() => ReportPendingAsync(item, item.Token));
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (owner.IsEnabled() && _item is { Latest: { } latest } item)
                {
                    _disposed = true;
                    _completing = true;
                    item.Pending = latest;
                    if (item.WorkerRunning)
                        return;

                    item.WorkerRunning = true;
                    _ = Task.Run(() => ReportPendingAsync(item, item.Token));
                    return;
                }

                CancelLocked();
            }
        }

        private bool ShouldReport(Item item, PlaybackPresenceState state)
        {
            return !item.Started
                ? !state.IsPaused &&
                  (item.LastReport is not { } last ||
                   owner._clock.GetElapsedTime(last) >= ProgressInterval)
                : item.LastReport is not { } lastReport
                    ? !state.IsPaused
                    : item.LastPaused != state.IsPaused ||
                      (!state.IsPaused && owner._clock.GetElapsedTime(lastReport) >= ProgressInterval);
        }

        private async Task ReportPendingAsync(Item item, CancellationToken token)
        {
            while (true)
            {
                PlaybackPresenceState state;
                lock (_lock)
                {
                    var eligible = item.Pending is { } pending &&
                                   (ShouldReport(item, pending) ||
                                    (_completing && owner.IsEnabled() &&
                                     item.LastSelected != pending &&
                                     (item.Started || (!pending.IsPaused && item.LastSelected is null))));
                    if (!ReferenceEquals(_item, item) || (!_completing && _disposed) || !eligible)
                    {
                        item.Pending = null;
                        item.WorkerRunning = false;
                        if (_completing && ReferenceEquals(_item, item)) CancelLocked();
                        return;
                    }

                    state = item.Pending!;
                    item.Pending = null;
                    item.LastSelected = state;
                    item.LastReport = owner._clock.GetTimestamp();
                    item.LastPaused = state.IsPaused;
                }

                try
                {
                    if (!CanReport(item, token)) continue;
                    item.Reporter ??= await owner._createReporter!(item.VideoId, token).ConfigureAwait(false);
                    if (!CanReport(item, token)) continue;
                    if (!item.Started)
                    {
                        if (state.IsPaused) continue;
                        await item.Reporter.StartAsync(token).ConfigureAwait(false);
                        lock (_lock)
                        {
                            if (token.IsCancellationRequested || !ReferenceEquals(_item, item) ||
                                !owner.IsEnabled())
                                continue;
                            item.Started = true;
                        }
                    }

                    lock (_lock)
                    {
                        if (token.IsCancellationRequested || !ReferenceEquals(_item, item) ||
                            !item.Started || !owner.IsEnabled())
                            continue;
                        item.LastReport = owner._clock.GetTimestamp();
                    }

                    await item.Reporter.ReportAsync(state, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    Logger.Debug(exception, "Could not report YouTube playback progress");
                }
            }
        }

        private bool CanReport(Item item, CancellationToken token)
        {
            lock (_lock)
            {
                return !token.IsCancellationRequested && ReferenceEquals(_item, item) && owner.IsEnabled();
            }
        }

        private void ForgetItem()
        {
            var previous = _item;
            _item = null;
            if (previous is null) return;
            previous.Pending = null;
            CancelAndDisposeAsync(previous.Cancellation).FireAndForget(Logger);
        }

        public void DisableConsent()
        {
            CancellationTokenSource previous;
            lock (_lock)
            {
                if (_completing)
                {
                    CancelLocked();
                    return;
                }

                if (_disposed) return;
                previous = _consent;
                _consent = new CancellationTokenSource();
                ForgetItem();
            }

            CancelAndDisposeAsync(previous).FireAndForget(Logger);
        }

        public void Cancel()
        {
            lock (_lock)
            {
                CancelLocked();
            }
        }

        private void CancelLocked()
        {
            if (_disposed && !_completing) return;
            _disposed = true;
            _completing = false;
            ForgetItem();
            CancelAndDisposeAsync(_consent).FireAndForget(Logger);
            owner.Remove(this);
        }

        private static async Task CancelAndDisposeAsync(CancellationTokenSource source)
        {
            using (source)
            {
                await source.CancelAsync().ConfigureAwait(false);
            }
        }

        private sealed class Item
        {
            public bool LastPaused;
            public long? LastReport;
            public PlaybackPresenceState? LastSelected;
            public PlaybackPresenceState? Latest;
            public PlaybackPresenceState? Pending;
            public IPlaybackReporter? Reporter;
            public bool Started;
            public bool WorkerRunning;

            public Item(VideoId videoId, CancellationToken consentToken)
            {
                VideoId = videoId;
                Cancellation = CancellationTokenSource.CreateLinkedTokenSource(consentToken);
                Token = Cancellation.Token;
            }

            public VideoId VideoId { get; }
            public CancellationTokenSource Cancellation { get; }
            public CancellationToken Token { get; }
        }
    }

    private sealed class NoopTelemetrySession : IYouTubePlaybackTelemetrySession
    {
        public static NoopTelemetrySession Instance { get; } = new();

        public void UpdateQueue(PlaybackRequest request, int currentIndex)
        {
        }

        public void UpdateState(PlaybackPresenceState state)
        {
        }

        public void Dispose()
        {
        }
    }
}