using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Player.Osd;
using SilverScreen.Player.Prompts;
using SilverScreen.Player.Status;
using SilverScreen.Player.Timeline;
using SilverScreen.Shell;

namespace SilverScreen.Player;

/// <summary>
///     Single reactive source of truth for the embedded player.
///     Coordinates <see cref="IMpvEngine" />, <see cref="PlaybackSourceLoader" />,
///     <see cref="PlaybackCoordinator" />, <see cref="DesktopMediaIntegration" />,
///     queue synchronization, quality/subtitle selection, and content sidecars
///     (video details, SponsorBlock, watch progress/resume, engagement/ratings).
/// </summary>
public sealed partial class PlayerViewModel : INotifyPropertyChanged, IDesktopPlaybackController, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<PlayerViewModel>();

    private readonly HashSet<string> _autoSkippedSegmentIds = new(StringComparer.Ordinal);
    private readonly PlayerDependencies _dependencies;
    private readonly DesktopMediaIntegration? _desktopMedia;
    private readonly Action<Action> _dispatch;
    private readonly IMpvEngine _engine;
    private readonly PlayerOsdState _osdState = new();
    private readonly PlaybackSourceLoader _sourceLoader;

    private string _activeQuality = "Best";
    private IReadOnlyList<MpvChapter> _apiChapters = [];
    private PlayerAudioState _audio = PlayerAudioState.Default;
    private CookieFileLease? _cookieFile;
    private int _currentPlaylistIndex = -1;
    private ResolvedMedia? _currentResolvedMedia;
    private VideoSummary? _currentVideo;
    private bool _disposed;
    private IReadOnlyList<MpvChapter> _effectiveChapters = [];
    private PlayerEngagementState _engagement;
    private PlayerErrorState? _error;
    private bool _hadSeek;
    private bool _handledResumeForCurrentVideo;
    private bool _hasMedia;
    private bool _hasRetriedCurrentItem;
    private bool _isChromeVisible = true;
    private bool _isCommentsOpen;
    private bool _isEnded;
    private bool _isFullscreen;
    private bool _isInfoPanelOpen;
    private bool _isPaused = true;
    private bool _isQueueOpen;
    private bool _isRendererReady;
    private bool _isResolvingSource;
    private bool _isScrubbing;
    private bool _isStatsOpen;
    private bool _isVoting;
    private string? _lastPlaybackVideoId;
    private DateTimeOffset? _lastRecoveryAt;
    private PlaybackRequest? _lastRequest;
    private PlayerLoadingState _loading = PlayerLoadingState.Idle;
    private bool _pendingLoadWhenRendererReady;
    private MpvMediaSource? _pendingSourceForRenderer;
    private long _pendingSourceVersion;
    private long _playbackId;
    private bool _playbackProgressLoaded;
    private MpvState _playbackState = MpvState.Idle;
    private SponsorBlockSegment? _previousManualSegment;
    private PlayerPromptState _prompt = PlayerPromptState.None;
    private IReadOnlyList<QualityOption> _qualityOptions = [new("Best", "Best", false)];
    private PlayerQueueState _queue = PlayerQueueState.Empty;
    private IReadOnlyList<YouTubeReplayHeatmapSegment> _replayHeatmap = [];
    private int _selectedQualityIndex;
    private CancellationTokenSource? _sidecarCts;
    private long _sidecarVersion;
    private CancellationTokenSource? _sourceCts;
    private long _sourceVersion;
    private double _speed = 1.0;
    private string _sponsorBlockConfigKey = string.Empty;
    private IReadOnlyList<SponsorBlockSegment> _sponsorBlockSegments = [];
    private IReadOnlyList<MpvSubtitleTrack> _subtitleTracks = [];
    private bool _syncingQueue;
    private PlayerVideoDetailsState _videoDetails = PlayerVideoDetailsState.Empty;
    private bool _wasPaused;
    private YouTubePlaybackProgress? _youtubePlaybackProgress;

    public PlayerViewModel(
        IMpvEngine engine,
        PlaybackSourceLoader sourceLoader,
        PlayerDependencies dependencies,
        Action<Action> dispatch,
        DesktopMediaIntegration? desktopMedia = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _sourceLoader = sourceLoader ?? throw new ArgumentNullException(nameof(sourceLoader));
        _dependencies = dependencies ?? throw new ArgumentNullException(nameof(dependencies));
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _desktopMedia = desktopMedia;

        var prefs = _dependencies.Preferences.GetPreferences();
        _engagement = PlayerEngagementState.Empty(prefs.RydEnabled);
        _sponsorBlockConfigKey = PlayerSponsorBlockState.GetSponsorBlockConfigurationKey(prefs);

        _desktopMedia?.AttachController(this);
        _engine.StateChanged += OnEngineStateChanged;
        _engine.MediaEnded += OnEngineMediaEnded;
        _engine.EngineError += OnEngineError;
        _engine.StreamDelayDetected += OnEngineStreamDelayDetected;
        _dependencies.Queue.Changed += OnExternalQueueChanged;
        _dependencies.Preferences.PreferencesChanged += OnPreferencesChanged;
    }

    public IMpvEngine Engine => _engine;
    public PlaybackRequest? Request { get; private set; }
    public string? CookieFilePath => _cookieFile?.Path;

    public MpvState PlaybackState
    {
        get => _playbackState;
        private set => SetProperty(ref _playbackState, value);
    }

    public VideoSummary? CurrentVideo
    {
        get => _currentVideo;
        private set => SetProperty(ref _currentVideo, value);
    }

    public int CurrentPlaylistIndex
    {
        get => _currentPlaylistIndex;
        private set => SetProperty(ref _currentPlaylistIndex, value);
    }

    public bool HasMedia
    {
        get => _hasMedia;
        private set
        {
            if (SetProperty(ref _hasMedia, value))
                OnPropertyChanged(nameof(IsPlaying));
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
                OnPropertyChanged(nameof(IsPlaying));
        }
    }

    public bool IsEnded
    {
        get => _isEnded;
        private set
        {
            if (SetProperty(ref _isEnded, value))
                OnPropertyChanged(nameof(IsPlaying));
        }
    }

    public bool IsPlaying => _hasMedia && !_isPaused && !_isEnded;

    public PlayerLoadingState Loading
    {
        get => _loading;
        private set => SetProperty(ref _loading, value);
    }

    public PlayerAudioState Audio
    {
        get => _audio;
        private set => SetProperty(ref _audio, value);
    }

    public double Speed
    {
        get => _speed;
        private set => SetProperty(ref _speed, value);
    }

    public IReadOnlyList<MpvSubtitleTrack> SubtitleTracks
    {
        get => _subtitleTracks;
        private set => SetProperty(ref _subtitleTracks, value);
    }

    public IReadOnlyList<MpvChapter> EffectiveChapters
    {
        get => _effectiveChapters;
        private set => SetProperty(ref _effectiveChapters, value);
    }

    public IReadOnlyList<SponsorBlockSegment> SponsorBlockSegments
    {
        get => _sponsorBlockSegments;
        private set => SetProperty(ref _sponsorBlockSegments, value);
    }

    public IReadOnlyList<YouTubeReplayHeatmapSegment> ReplayHeatmap
    {
        get => _replayHeatmap;
        private set => SetProperty(ref _replayHeatmap, value);
    }

    public PlayerQueueState Queue
    {
        get => _queue;
        private set => SetProperty(ref _queue, value);
    }

    public IReadOnlyList<QualityOption> QualityOptions
    {
        get => _qualityOptions;
        private set => SetProperty(ref _qualityOptions, value);
    }

    public int SelectedQualityIndex
    {
        get => _selectedQualityIndex;
        private set => SetProperty(ref _selectedQualityIndex, value);
    }

    public PlayerVideoDetailsState VideoDetails
    {
        get => _videoDetails;
        private set => SetProperty(ref _videoDetails, value);
    }

    public PlayerEngagementState Engagement
    {
        get => _engagement;
        private set => SetProperty(ref _engagement, value);
    }

    public PlayerPromptState Prompt
    {
        get => _prompt;
        private set => SetProperty(ref _prompt, value);
    }

    public PlayerErrorState? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    public bool IsInfoPanelOpen
    {
        get => _isInfoPanelOpen;
        private set => SetProperty(ref _isInfoPanelOpen, value);
    }

    public bool IsStatsOpen
    {
        get => _isStatsOpen;
        private set => SetProperty(ref _isStatsOpen, value);
    }

    public bool IsCommentsOpen
    {
        get => _isCommentsOpen;
        private set => SetProperty(ref _isCommentsOpen, value);
    }

    public bool IsQueueOpen
    {
        get => _isQueueOpen;
        private set
        {
            if (SetProperty(ref _isQueueOpen, value))
                RefreshQueueState();
        }
    }

    public bool IsFullscreen
    {
        get => _isFullscreen;
        private set => SetProperty(ref _isFullscreen, value);
    }

    public bool IsChromeVisible
    {
        get => _isChromeVisible;
        private set => SetProperty(ref _isChromeVisible, value);
    }

    public bool IsScrubbing
    {
        get => _isScrubbing;
        set => SetProperty(ref _isScrubbing, value);
    }

    public bool CanVote => CurrentVideo is { } v &&
                           PlaybackRequest.LooksLikeYouTubeVideoId(v.Id) &&
                           _dependencies.Session.GetCurrentSession().IsSignedIn;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<OsdDisplayModel>? OsdRequested;
    public event Action<TimeSpan>? StreamDelayDetected;
    public event Action<double, bool>? SeekPerformed;
    public event Action? PlaybackStateChanged;
    public event Action? PresentRequested;
    public event Action? ReturnToShellRequested;
    public event Action? ChromeActivityRequested;
    public event Action<string>? OpenExternalLinkRequested;
    public event Action? FocusSurfaceRequested;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _engine.StateChanged -= OnEngineStateChanged;
        _engine.MediaEnded -= OnEngineMediaEnded;
        _engine.EngineError -= OnEngineError;
        _engine.StreamDelayDetected -= OnEngineStreamDelayDetected;
        _dependencies.Queue.Changed -= OnExternalQueueChanged;
        _dependencies.Preferences.PreferencesChanged -= OnPreferencesChanged;
        _desktopMedia?.AttachController(null);

        ResetSession(stopEngine: false);
        _osdState.Reset();
    }

    // --- Presentation & Session Lifecycle ---

    public Task<string> PresentAsync(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Videos.IsDefaultOrEmpty)
            return Task.FromResult("No videos to play.");

        request = ResolveUnsetLocalPaths(request);

        var validationError = ValidatePlaybackRequest(request);
        if (validationError is not null)
        {
            Logger.Warning("Playback request rejected: {Error}", validationError);
            return Task.FromResult(validationError);
        }

        if (!_engine.IsAvailable)
            return Task.FromResult(_engine.AvailabilityError ?? RuntimeDependencyGuidance.LibMpvUnavailable);

        Dispatch(() => StartPresentation(request));
        return Task.FromResult("Opening embedded player.");
    }

    public bool IsSameVideoPlaying(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || CurrentVideo is null || Error is not null || request.Videos.IsDefaultOrEmpty)
            return false;

        var target = PlaybackCoordinator.GetVideoAt(request, request.EffectiveStartIndex);
        return target is not null &&
               !string.IsNullOrWhiteSpace(target.Id) &&
               string.Equals(CurrentVideo.Id, target.Id, StringComparison.Ordinal);
    }

    public void NotifyRendererReady()
    {
        _isRendererReady = true;

        if (_pendingSourceForRenderer is { } pendingSource && _pendingSourceVersion == _sourceVersion)
        {
            _pendingSourceForRenderer = null;
            _pendingLoadWhenRendererReady = false;
            _engine.Load(pendingSource);
            UpdateLoadingState();
            return;
        }

        _pendingSourceForRenderer = null;
        if (!_pendingLoadWhenRendererReady || Request is null || CurrentVideo is null)
            return;

        _pendingLoadWhenRendererReady = false;
        StartLoadCurrentItem();
    }

    public void NotifyRendererUnrealized()
    {
        _isRendererReady = false;
    }

    public void ReturnToShell()
    {
        EndSession(stopEngine: true);
        ReturnToShellRequested?.Invoke();
    }

    public void EndSession(bool stopEngine = true)
    {
        if (_disposed) return;
        ResetSession(stopEngine);
        PlaybackStateChanged?.Invoke();
    }

    public void Retry()
    {
        if (_disposed) return;

        if (Request is not null && CurrentVideo is not null)
        {
            Error = null;
            _hasRetriedCurrentItem = false;
            _lastRecoveryAt = null;
            StartLoadCurrentItem();
            return;
        }

        if (_lastRequest is not null)
            StartPresentation(_lastRequest);
    }

    // --- Playback Controls (also serves IDesktopPlaybackController for MPRIS) ---

    public void TogglePause()
    {
        if (_disposed) return;
        if (IsEnded)
        {
            Restart();
            return;
        }

        var nextPaused = !IsPaused;
        _engine.TogglePause();
        IsPaused = nextPaused;
        EmitOsd(_osdState.ProcessPlayPause(nextPaused));
        PlaybackStateChanged?.Invoke();
    }

    public void Restart()
    {
        if (_disposed) return;

        if (!HasMedia)
        {
            if (Request is not null && CurrentVideo is not null)
            {
                Error = null;
                IsEnded = false;
                _hasRetriedCurrentItem = false;
                _lastRecoveryAt = null;
                StartLoadCurrentItem();
                PlaybackStateChanged?.Invoke();
            }

            return;
        }

        IsEnded = false;
        IsPaused = false;
        SeekAbsolute(0, exact: true, showOsd: false);
        _engine.SetPaused(false);
        EmitOsd(_osdState.ProcessPlayPause(false));
        PlaybackStateChanged?.Invoke();
    }

    public void SetPaused(bool paused)
    {
        if (_disposed) return;
        _engine.SetPaused(paused);
    }

    public void Stop()
    {
        EndSession(stopEngine: true);
    }

    public void SeekRelative(double seconds)
    {
        SeekRelative(seconds, showOsd: true);
    }

    public void SeekRelative(double seconds, bool showOsd)
    {
        if (_disposed) return;
        _engine.SeekRelative(seconds);
        if (showOsd)
            EmitOsd(_osdState.ProcessSeek((int)Math.Round(seconds)));
    }

    public void SeekAbsolute(double seconds)
    {
        SeekAbsolute(seconds, exact: true, showOsd: false);
    }

    public void SeekAbsolute(double seconds, bool exact, bool showOsd = false)
    {
        if (_disposed) return;
        var clamped = Math.Max(0, seconds);
        SeekPerformed?.Invoke(clamped, exact);
        _engine.SeekAbsolute(clamped, exact);
        if (showOsd)
            EmitOsd(_osdState.ProcessSeekToPosition(TimeSpan.FromSeconds(clamped)));
    }

    public void SeekToBeginning()
    {
        if (_disposed) return;
        SeekAbsolute(0, exact: true, showOsd: false);
        EmitOsd(_osdState.ProcessSeekToBeginning());
    }

    public void SeekToFraction(double fraction)
    {
        if (_disposed || !HasMedia || PlaybackState.IsLive) return;
        var duration = PlaybackState.Duration > TimeSpan.Zero
            ? PlaybackState.Duration
            : CurrentVideo?.Duration ?? TimeSpan.Zero;
        if (duration <= TimeSpan.Zero) return;

        var target = Math.Clamp(fraction, 0, 1) * duration.TotalSeconds;
        SeekAbsolute(target, exact: true, showOsd: true);
    }

    public void StepFrame(bool forward)
    {
        if (_disposed) return;
        _engine.StepFrame(forward);
    }

    public void SetVolume(double volume)
    {
        SetVolume(volume, showOsd: false);
    }

    public void SetVolume(double volume, bool showOsd)
    {
        if (_disposed) return;
        var clamped = Math.Clamp(volume, 0, 100);
        _engine.SetVolume(clamped);
        Audio = Audio with { Volume = clamped };
        if (showOsd)
            EmitOsd(_osdState.ProcessVolume(clamped, Audio.IsMuted));
    }

    public void AdjustVolume(double delta)
    {
        if (_disposed) return;
        var next = Math.Clamp(Audio.Volume + delta, 0, 100);
        _engine.AdjustVolume(delta);
        Audio = new PlayerAudioState(next, false);
        EmitOsd(_osdState.ProcessVolume(next, false));
    }

    public void ToggleMute()
    {
        if (_disposed) return;
        var nextMuted = !Audio.IsMuted;
        _engine.ToggleMute();
        Audio = Audio with { IsMuted = nextMuted };
        EmitOsd(_osdState.ProcessVolume(Audio.Volume, nextMuted));
    }

    public void SetSpeed(double speed)
    {
        SetSpeed(speed, showOsd: false);
    }

    public void SetSpeed(double speed, bool showOsd)
    {
        if (_disposed) return;
        var clamped = Math.Clamp(speed, 0.25, 4.0);
        _engine.SetSpeed(clamped);
        Speed = clamped;
        if (showOsd)
            EmitOsd(_osdState.ProcessSpeed(clamped));
    }

    public void AdjustSpeed(double delta)
    {
        SetSpeed(Speed + delta, showOsd: true);
    }

    public void NextVideo()
    {
        if (_disposed || Request is null) return;
        var target = CurrentPlaylistIndex + 1;
        if (target >= Request.Videos.Length) return;
        PlayPlaylistIndex(target);
        EmitOsd(_osdState.ProcessNextVideo());
    }

    public void PreviousVideo()
    {
        if (_disposed || Request is null) return;
        var target = CurrentPlaylistIndex - 1;
        if (target < 0) return;
        PlayPlaylistIndex(target);
        EmitOsd(_osdState.ProcessPreviousVideo());
    }

    public void PlayPlaylistIndex(int index)
    {
        if (_disposed || Request is null || index < 0 || index >= Request.Videos.Length)
            return;

        var video = Request.Videos[index];
        CurrentPlaylistIndex = index;
        CurrentVideo = video;
        Error = null;
        _hasRetriedCurrentItem = false;
        _lastRecoveryAt = null;
        _currentResolvedMedia = null;
        _activeQuality = _dependencies.Preferences.GetPreferences().Quality.ToPersistedString();

        RefreshQueueState();
        LoadSidecarsForVideo(video);
        StartLoadCurrentItem();
        PlaybackStateChanged?.Invoke();
    }

    // --- Subtitles & Quality ---

    public void SelectSubtitleTrack(long trackId, bool savePreference = true)
    {
        if (_disposed) return;
        _engine.SelectSubtitleTrack(trackId);
        SubtitleTracks = MpvTrackParser.WithSelectedSubtitle(SubtitleTracks, trackId);

        if (!savePreference) return;

        var selected = SubtitleTracks.FirstOrDefault(t => t.Id == trackId);
        var prefs = _dependencies.Preferences.GetPreferences();
        var updated = trackId == 0 || selected is null
            ? prefs with { SubtitlesEnabled = false }
            : prefs with { SubtitlesEnabled = true, PreferredSubtitleLanguage = selected.Language };

        if (updated == prefs) return;
        try
        {
            _dependencies.Preferences.SavePreferences(updated);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to persist subtitle preference");
        }
    }

    public void TogglePreferredSubtitle()
    {
        if (_disposed) return;
        if (SubtitleTracks.Count == 0)
        {
            EmitOsd(_osdState.ProcessSubtitles("Unavailable"));
            return;
        }

        var current = SubtitleTracks.FirstOrDefault(static t => t.IsSelected);
        if (current is not null)
        {
            SelectSubtitleTrack(0, savePreference: true);
            EmitOsd(_osdState.ProcessSubtitles("Off"));
            return;
        }

        var preferredLang = _dependencies.Preferences.GetPreferences().PreferredSubtitleLanguage;
        var match = FindPreferredTrack(SubtitleTracks, preferredLang) ?? SubtitleTracks[0];
        SelectSubtitleTrack(match.Id, savePreference: true);
        EmitOsd(_osdState.ProcessSubtitles(match.Label));
    }

    public void SelectQuality(QualityOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (_disposed || Request is null || CurrentVideo is not { } current)
            return;

        var index = CurrentPlaylistIndex;
        if (index < 0 || index >= Request.Videos.Length)
            return;

        string? nextLocalPath = null;
        if (option.IsOffline)
        {
            nextLocalPath = _dependencies.Library?.TryGetPlayableEntry(current.Id)
                ?.ResolveFilePath(_dependencies.Library.LibraryDirectory);
            if (string.IsNullOrWhiteSpace(nextLocalPath))
                return;
        }

        var idxInList = FindQualityOptionIndex(QualityOptions, option.Quality, option.IsOffline);
        if (idxInList >= 0)
            SelectedQualityIndex = idxInList;

        if (!string.Equals(current.LocalFilePath, nextLocalPath, StringComparison.Ordinal))
        {
            var updatedVideo = current with { LocalFilePath = nextLocalPath };
            var videos = Request.Videos.SetItem(index, updatedVideo);
            var updatedRequest = new PlaybackRequest(videos, index);
            Request = updatedRequest;
            _lastRequest = updatedRequest;
            CurrentVideo = updatedVideo;
            ReplaceQueueSilently(videos);
            if (_playbackId != 0)
                _dependencies.PlaybackCoordinator.UpdateActivePlaybackQueue(_playbackId, updatedRequest, index);
        }

        _activeQuality = option.Quality;
        _hasRetriedCurrentItem = false;
        _lastRecoveryAt = null;
        Error = null;

        var preservePosition = HasMedia ? PlaybackState.Position : (TimeSpan?)null;
        var preservePaused = HasMedia && PlaybackState.IsPaused;
        var selectedSubLang = SubtitleTracks.FirstOrDefault(static t => t.IsSelected)?.Language;

        StartLoadCurrentItem(
            startPosition: preservePosition,
            startPaused: preservePaused,
            restoreVolume: HasMedia ? Audio.Volume : null,
            restoreSpeed: HasMedia ? Speed : null,
            preferredSubtitleOverride: selectedSubLang);
    }

    // --- UI Panels, Overlays & Navigation ---

    public void ToggleInfoPanel()
    {
        SetInfoPanelOpen(!IsInfoPanelOpen, showOsd: true);
    }

    public void SetInfoPanelOpen(bool open, bool showOsd = false)
    {
        if (_disposed || (open && CurrentVideo is null)) return;
        if (IsInfoPanelOpen == open) return;
        IsInfoPanelOpen = open;
        if (showOsd) EmitOsd(_osdState.ProcessVideoInfo(open));
        if (!open && HasMedia) FocusSurfaceRequested?.Invoke();
    }

    public void ToggleStats()
    {
        IsStatsOpen = !IsStatsOpen;
    }

    public void SetStatsOpen(bool open)
    {
        IsStatsOpen = open;
    }

    public void SetCommentsOpen(bool open)
    {
        if (IsCommentsOpen == open) return;
        IsCommentsOpen = open;
        if (!open && HasMedia) FocusSurfaceRequested?.Invoke();
    }

    public void ToggleQueue()
    {
        SetQueueOpen(!IsQueueOpen, showOsd: true);
    }

    public void SetQueueOpen(bool open, bool showOsd = false)
    {
        if (IsQueueOpen == open) return;
        IsQueueOpen = open;
        if (showOsd) EmitOsd(_osdState.ProcessQueue(open));
        if (!open && HasMedia) FocusSurfaceRequested?.Invoke();
    }

    public void SetFullscreen(bool isFullscreen, bool showOsd = false)
    {
        IsFullscreen = isFullscreen;
        if (showOsd) EmitOsd(_osdState.ProcessFullscreen(isFullscreen));
    }

    public void SetChromeVisible(bool visible)
    {
        IsChromeVisible = visible;
    }

    public void RegisterChromeActivity()
    {
        ChromeActivityRequested?.Invoke();
    }

    public void OpenExternalLink(string url)
    {
        if (!string.IsNullOrWhiteSpace(url))
            OpenExternalLinkRequested?.Invoke(url);
    }

    public void OpenFailedVideoInBrowser()
    {
        var url = Error?.FailedVideo is { } v
            ? v.WatchUrl ?? PlaybackRequest.BuildWatchUrl(v.Id)
            : null;
        if (!string.IsNullOrWhiteSpace(url))
            OpenExternalLink(url);
    }

    public PlaybackStats? GetPlaybackStats(bool includeTracks = false)
    {
        return _engine.GetPlaybackStats(includeTracks, CurrentVideo?.Title);
    }

    // --- Internal Session & Engine Handling ---

    private void StartPresentation(PlaybackRequest request)
    {
        if (_disposed) return;

        if (IsSameVideoPlaying(request))
        {
            PresentRequested?.Invoke();
            if (HasMedia) FocusSurfaceRequested?.Invoke();
            return;
        }

        ResetSession(stopEngine: Request is not null || HasMedia);

        var startIndex = request.EffectiveStartIndex;
        var first = PlaybackCoordinator.GetVideoAt(request, startIndex);
        if (first is null || string.IsNullOrWhiteSpace(first.Id))
        {
            FailPlayback("That video is missing its id, so playback cannot start.");
            return;
        }

        Request = request;
        _lastRequest = request;
        CurrentPlaylistIndex = startIndex;
        CurrentVideo = first;
        _activeQuality = _dependencies.Preferences.GetPreferences().Quality.ToPersistedString();
        _playbackId = _dependencies.PlaybackCoordinator.RegisterActivePlayback(request);
        _cookieFile = _dependencies.PlaybackCoordinator.AcquireCookieFileLease();

        ReplaceQueueSilently(request.Videos);
        RefreshQueueState();
        LoadSidecarsForVideo(first);
        Loading = new PlayerLoadingState(true, false, 0);
        RegisterChromeActivity();
        PresentRequested?.Invoke();

        // Start resolving the stream immediately so YouTube network latency overlaps with
        // GTK GLArea realization and libmpv renderer initialization.
        _pendingLoadWhenRendererReady = !_isRendererReady;
        StartLoadCurrentItem();

        PlaybackStateChanged?.Invoke();
    }

    private void StartLoadCurrentItem(
        MediaResolutionMode mode = MediaResolutionMode.Standard,
        TimeSpan? initialDelay = null,
        TimeSpan? startPosition = null,
        bool startPaused = false,
        double? restoreVolume = null,
        double? restoreSpeed = null,
        string? preferredSubtitleOverride = null)
    {
        if (_disposed || Request is null || CurrentVideo is null) return;

        CancelSourceLoad();
        var version = ++_sourceVersion;
        var cts = new CancellationTokenSource();
        _sourceCts = cts;

        _isResolvingSource = true;
        IsEnded = false;
        UpdateLoadingState();

        var video = CurrentVideo;
        var prefs = _dependencies.Preferences.GetPreferences();
        var options = new PlaybackSourceOptions(
            _activeQuality,
            prefs,
            KeepOpen: !ShouldAutoAdvance(),
            Mode: mode,
            InitialDelay: initialDelay,
            StartPosition: startPosition,
            StartPaused: startPaused,
            RestoreVolume: restoreVolume,
            RestoreSpeed: restoreSpeed,
            PreferredSubtitleLanguageOverride: preferredSubtitleOverride);

        _sourceLoader.PreloadUpcoming(Request.Videos, CurrentPlaylistIndex);
        ResolveAndLoadAsync(video, options, version, cts.Token).FireAndForget(Logger);
    }

    private async Task ResolveAndLoadAsync(
        VideoSummary video,
        PlaybackSourceOptions options,
        long version,
        CancellationToken cancellationToken)
    {
        PlaybackSourceLoadResult result;
        try
        {
            result = await _sourceLoader.LoadAsync(
                video,
                options,
                delay => Dispatch(() =>
                {
                    if (!_disposed && version == _sourceVersion)
                        StreamDelayDetected?.Invoke(delay);
                }),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            result = new PlaybackSourceLoadResult.Failure(ex.Message);
        }

        Dispatch(() =>
        {
            if (_disposed || cancellationToken.IsCancellationRequested || version != _sourceVersion)
                return;

            _isResolvingSource = false;
            switch (result)
            {
                case PlaybackSourceLoadResult.Success(var source, var resolved):
                    _currentResolvedMedia = resolved;
                    if (_isRendererReady)
                    {
                        _pendingSourceForRenderer = null;
                        _pendingLoadWhenRendererReady = false;
                        _engine.Load(source);
                    }
                    else
                    {
                        _pendingSourceForRenderer = source;
                        _pendingSourceVersion = version;
                        _pendingLoadWhenRendererReady = true;
                    }

                    UpdateLoadingState();
                    break;
                case PlaybackSourceLoadResult.Failure(var errorMessage):
                    _pendingSourceForRenderer = null;
                    _pendingLoadWhenRendererReady = false;
                    UpdateLoadingState();
                    FailPlayback(errorMessage);
                    break;
            }
        });
    }

    private void OnEngineStateChanged(object? sender, MpvState state)
    {
        if (_disposed) return;
        if (Request is null && !state.HasMedia && !state.IsLoading)
            return;

        var previousPosition = PlaybackState.Position;
        var wasEnded = IsEnded;
        PlaybackState = state;
        HasMedia = state.HasMedia;
        if (!IsScrubbing)
            IsPaused = state.IsPaused;
        IsEnded = state.HasMedia && state.IsEofReached;

        Audio = new PlayerAudioState(state.Volume, state.IsMuted);
        Speed = state.Speed;
        SubtitleTracks = state.SubtitleTracks;
        UpdateEffectiveChapters();
        UpdateLoadingState();

        if (Request is not null && state.HasMedia && _playbackId != 0)
        {
            var presenceState = new PlaybackPresenceState(
                CurrentPlaylistIndex,
                state.Position,
                state.Duration,
                state.IsPaused,
                state.Speed,
                DateTimeOffset.UtcNow);
            _dependencies.PlaybackCoordinator.UpdateActivePlayback(_playbackId, presenceState, CurrentVideo?.Id);
        }

        _desktopMedia?.UpdatePlayback(Request, CurrentPlaylistIndex, state);

        if (state.HasMedia && CurrentVideo is not null)
        {
            EvaluateResume(state);
            EvaluateSponsorBlock(state, previousPosition);
        }

        _lastPlaybackVideoId = CurrentVideo?.Id;
        _wasPaused = state.IsPaused;
        if (!wasEnded && IsEnded)
            RegisterChromeActivity();
        PlaybackStateChanged?.Invoke();
    }

    private void OnEngineMediaEnded(object? sender, MpvMediaEndedEventArgs args)
    {
        if (_disposed || Request is null || CurrentVideo is null) return;

        switch (args.Reason)
        {
            case MpvEndReason.Eof:
                if (ShouldAutoAdvance())
                {
                    PlayPlaylistIndex(CurrentPlaylistIndex + 1);
                }
                else if (!IsEnded)
                {
                    IsEnded = true;
                    IsPaused = true;
                    RegisterChromeActivity();
                    PlaybackStateChanged?.Invoke();
                }

                break;

            case MpvEndReason.Error:
                var hadMedia = HasMedia;
                var plan = _sourceLoader.TryPlanRecovery(
                    CurrentVideo, args, _currentResolvedMedia, hadMedia, _hasRetriedCurrentItem, _lastRecoveryAt);

                if (plan is not null)
                {
                    _hasRetriedCurrentItem = true;
                    _lastRecoveryAt = DateTimeOffset.UtcNow;
                    Logger.Warning(
                        "Stream playback failed ({Detail}); recovering via {Mode} for {VideoId} (delay: {DelayMs}ms)",
                        DiagnosticSanitizer.Sanitize(args.ErrorDetail), plan.Mode, CurrentVideo.Id,
                        (int)(plan.RetryDelay?.TotalMilliseconds ?? 0));

                    var selectedSubLang = SubtitleTracks.FirstOrDefault(static t => t.IsSelected)?.Language;
                    StartLoadCurrentItem(
                        mode: plan.Mode,
                        initialDelay: plan.RetryDelay,
                        startPosition: hadMedia ? PlaybackState.Position : null,
                        startPaused: hadMedia && PlaybackState.IsPaused,
                        restoreVolume: hadMedia ? Audio.Volume : null,
                        restoreSpeed: hadMedia ? Speed : null,
                        preferredSubtitleOverride: selectedSubLang);
                }
                else
                {
                    FailPlayback(args.ErrorDetail ?? "Playback failed.");
                }

                break;
        }
    }

    private void OnEngineError(object? sender, string detail)
    {
        if (_disposed) return;
        FailPlayback(detail);
    }

    private void OnEngineStreamDelayDetected(object? sender, TimeSpan delay)
    {
        if (_disposed) return;
        StreamDelayDetected?.Invoke(delay);
    }

    private void FailPlayback(string detail)
    {
        if (_disposed) return;
        Logger.Error("Embedded playback failed: {Detail}", detail);

        var failedVideo = CurrentVideo ?? GetSelectedVideo(_lastRequest);
        CancelSourceLoad();
        CancelSidecarLoads();
        ReleaseSessionResources();

        _isResolvingSource = false;
        _pendingLoadWhenRendererReady = false;
        Request = null;
        CurrentVideo = null;
        CurrentPlaylistIndex = -1;
        HasMedia = false;
        IsPaused = true;
        IsEnded = false;
        Loading = PlayerLoadingState.Idle;
        Prompt = PlayerPromptState.None;
        Error = new PlayerErrorState(PlayerErrorClassifier.Classify(detail), failedVideo);
        RefreshQueueState();
        PlaybackStateChanged?.Invoke();
    }

    private void OnExternalQueueChanged(object? sender, EventArgs e)
    {
        Dispatch(() =>
        {
            if (_disposed || _syncingQueue || Request is null)
                return;

            var newVideos = _dependencies.Queue.Items.Select(static i => i.Video).ToImmutableArray();
            if (newVideos.SequenceEqual(Request.Videos))
                return;

            if (newVideos.IsDefaultOrEmpty)
            {
                EndSession(stopEngine: true);
                return;
            }

            var currentId = CurrentVideo?.Id;
            var matchedIndex = -1;
            if (!string.IsNullOrWhiteSpace(currentId))
                for (var i = 0; i < newVideos.Length; i++)
                    if (string.Equals(newVideos[i].Id, currentId, StringComparison.Ordinal))
                    {
                        matchedIndex = i;
                        break;
                    }

            if (matchedIndex < 0)
            {
                var nextIndex = Math.Clamp(CurrentPlaylistIndex, 0, newVideos.Length - 1);
                Request = new PlaybackRequest(newVideos, nextIndex);
                _lastRequest = Request;
                if (_playbackId != 0)
                    _dependencies.PlaybackCoordinator.UpdateActivePlaybackQueue(_playbackId, Request, nextIndex);
                PlayPlaylistIndex(nextIndex);
                return;
            }

            Request = new PlaybackRequest(newVideos, matchedIndex);
            _lastRequest = Request;
            CurrentPlaylistIndex = matchedIndex;
            CurrentVideo = newVideos[matchedIndex];
            if (_playbackId != 0)
                _dependencies.PlaybackCoordinator.UpdateActivePlaybackQueue(_playbackId, Request, matchedIndex);
            _engine.SetKeepOpen(!ShouldAutoAdvance());
            _sourceLoader.PreloadUpcoming(newVideos, matchedIndex);
            RefreshQueueState();
        });
    }

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        Dispatch(() =>
        {
            if (_disposed) return;

            if (Request is not null)
                _engine.SetKeepOpen(!ShouldAutoAdvance());

            if (preferences is { ResumePlaybackAutomatically: false, ResumePlaybackOnDemand: false })
                DismissResumePrompt();

            if (preferences.RydEnabled != Engagement.RydEnabled)
            {
                if (!preferences.RydEnabled)
                {
                    var nextEng = Engagement.Engagement is { Likes: { } likes }
                        ? new VideoEngagement(likes, null)
                        : null;
                    Engagement = Engagement with { RydEnabled = false, Engagement = nextEng };
                }
                else
                {
                    Engagement = Engagement with { RydEnabled = true };
                    if (CurrentVideo is { } video &&
                        PlaybackRequest.LooksLikeYouTubeVideoId(video.Id) &&
                        _sidecarCts is { } engCts)
                        FetchDislikesAsync(video.Id, _sidecarVersion, engCts.Token).FireAndForget(Logger);
                }
            }

            var newKey = PlayerSponsorBlockState.GetSponsorBlockConfigurationKey(preferences);
            if (newKey == _sponsorBlockConfigKey) return;
            _sponsorBlockConfigKey = newKey;

            if (preferences is { SponsorBlockAutoSkipEnabled: false, SponsorBlockSegmentDisplayEnabled: false })
            {
                SponsorBlockSegments = [];
                _previousManualSegment = null;
                DismissSponsorBlockPrompt();
                return;
            }

            if (CurrentVideo is null || !PlaybackRequest.LooksLikeYouTubeVideoId(CurrentVideo.Id))
                return;

            var categories = GetActiveSponsorBlockCategories(preferences);
            if (categories.Length > 0 && _sidecarCts is { } cts)
                FetchSponsorBlockAsync(CurrentVideo.Id, categories, _sidecarVersion, cts.Token).FireAndForget(Logger);
        });
    }

    // --- Helpers ---

    private void UpdateEffectiveChapters()
    {
        EffectiveChapters = PlaybackState.Chapters.Count > 0 ? PlaybackState.Chapters : _apiChapters;
    }

    private void UpdateLoadingState()
    {
        var isLoading = _isResolvingSource || _pendingSourceForRenderer is not null || PlaybackState.IsLoading;
        var isBuffering = !isLoading && PlaybackState.IsBuffering;
        var percent = isBuffering ? PlaybackState.BufferingPercent : 0;
        Loading = new PlayerLoadingState(isLoading, isBuffering, percent);
    }

    private void RefreshQueueState()
    {
        var count = Request?.Videos.Length ?? 0;
        var idx = CurrentPlaylistIndex;
        Queue = new PlayerQueueState(
            count,
            idx,
            CanGoPrevious: count > 1 && idx > 0,
            CanGoNext: count > 1 && idx >= 0 && idx < count - 1,
            IsSidebarOpen: IsQueueOpen);
    }

    private bool ShouldAutoAdvance()
    {
        return Request is not null &&
               _dependencies.Preferences.GetPreferences().AutoAdvanceNextVideo &&
               CurrentPlaylistIndex >= 0 &&
               CurrentPlaylistIndex + 1 < Request.Videos.Length;
    }

    private void ReplaceQueueSilently(ImmutableArray<VideoSummary> videos)
    {
        if (_dependencies.Queue.Items.Select(static i => i.Video).SequenceEqual(videos))
            return;

        _syncingQueue = true;
        try
        {
            _dependencies.Queue.Replace(videos);
        }
        finally
        {
            _syncingQueue = false;
        }
    }

    private PlaybackRequest ResolveUnsetLocalPaths(PlaybackRequest request)
    {
        var library = _dependencies.Library;
        if (library is null || request.Videos.IsDefaultOrEmpty)
            return request;

        var updated = new VideoSummary[request.Videos.Length];
        var changed = false;
        for (var i = 0; i < request.Videos.Length; i++)
        {
            var video = request.Videos[i];
            if (string.IsNullOrWhiteSpace(video.LocalFilePath) &&
                library.TryGetPlayableEntry(video.Id) is { } entry)
            {
                updated[i] = entry.ToPlayableVideoSummary(library.LibraryDirectory);
                changed = true;
            }
            else
            {
                updated[i] = video;
            }
        }

        return changed ? request with { Videos = [.. updated] } : request;
    }

    private void ResetSession(bool stopEngine)
    {
        CancelSourceLoad();
        CancelSidecarLoads();
        ReleaseSessionResources();

        _isResolvingSource = false;
        _pendingLoadWhenRendererReady = false;
        _currentResolvedMedia = null;
        _hasRetriedCurrentItem = false;
        _lastRecoveryAt = null;
        _lastPlaybackVideoId = null;
        _youtubePlaybackProgress = null;
        _playbackProgressLoaded = false;
        _handledResumeForCurrentVideo = false;
        _previousManualSegment = null;
        _autoSkippedSegmentIds.Clear();
        _apiChapters = [];

        Request = null;
        CurrentVideo = null;
        CurrentPlaylistIndex = -1;
        HasMedia = false;
        IsPaused = true;
        IsEnded = false;
        IsInfoPanelOpen = false;
        IsStatsOpen = false;
        IsCommentsOpen = false;
        IsQueueOpen = false;
        Loading = PlayerLoadingState.Idle;
        Error = null;
        Prompt = PlayerPromptState.None;
        SponsorBlockSegments = [];
        ReplayHeatmap = [];
        SubtitleTracks = [];
        EffectiveChapters = [];
        VideoDetails = PlayerVideoDetailsState.Empty;
        Engagement = PlayerEngagementState.Empty(_dependencies.Preferences.GetPreferences().RydEnabled);
        PlaybackState = MpvState.Idle with { Volume = Audio.Volume, IsMuted = Audio.IsMuted, Speed = Speed };
        RefreshQueueState();

        if (stopEngine)
            _engine.Stop();
    }

    private void CancelSourceLoad()
    {
        _sourceVersion++;
        _pendingSourceForRenderer = null;
        _pendingLoadWhenRendererReady = false;
        _sourceCts?.Cancel();
        _sourceCts?.Dispose();
        _sourceCts = null;
    }

    private void CancelSidecarLoads()
    {
        _sidecarVersion++;
        _sidecarCts?.Cancel();
        _sidecarCts?.Dispose();
        _sidecarCts = null;
    }

    private void ReleaseSessionResources()
    {
        if (_playbackId != 0)
        {
            _dependencies.PlaybackCoordinator.CompleteActivePlayback(_playbackId);
            _playbackId = 0;
        }

        _cookieFile?.Dispose();
        _cookieFile = null;
        _desktopMedia?.ClearPlayback();
    }

    private void EmitOsd(OsdDisplayModel model)
    {
        OsdRequested?.Invoke(model);
    }

    private void Dispatch(Action action)
    {
        if (_disposed) return;
        _dispatch(() =>
        {
            if (!_disposed) action();
        });
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private static int FindQualityOptionIndex(IReadOnlyList<QualityOption> options, string quality, bool isOffline)
    {
        for (var i = 0; i < options.Count; i++)
            if (options[i].IsOffline == isOffline &&
                string.Equals(options[i].Quality, quality, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private static MpvSubtitleTrack? FindPreferredTrack(
        IReadOnlyList<MpvSubtitleTrack> tracks,
        string? preferredLanguage)
    {
        if (string.IsNullOrWhiteSpace(preferredLanguage))
            return null;

        var trimmed = preferredLanguage.Trim();
        foreach (var track in tracks)
            if (string.Equals(track.Language, trimmed, StringComparison.OrdinalIgnoreCase))
                return track;

        foreach (var track in tracks)
            if (MpvTrackParser.SubtitleLanguageMatches(track.Language, trimmed))
                return track;

        return null;
    }

    private static VideoSummary? GetSelectedVideo(PlaybackRequest? request)
    {
        if (request is null || request.Videos.IsDefaultOrEmpty) return null;
        return request.Videos[request.EffectiveStartIndex];
    }

    private static string? ValidatePlaybackRequest(PlaybackRequest request)
    {
        if (request.Videos.IsDefaultOrEmpty)
            return PlaybackRequest.EmptyQueueMessage;

        foreach (var video in request.Videos)
        {
            if (!string.IsNullOrWhiteSpace(video.LocalFilePath))
            {
                if (!Path.IsPathFullyQualified(video.LocalFilePath))
                    return "Local playback path must be an absolute path.";
                continue;
            }

            if (string.IsNullOrWhiteSpace(video.Id) || !PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
                return "No playable URL is available.";
        }

        return null;
    }
}
