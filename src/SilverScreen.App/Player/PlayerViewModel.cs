using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player;

/// <summary>
///     Single reactive source of truth for the embedded player.
///     Coordinates <see cref="IMpvEngine" />, <see cref="PlaybackSourceLoader" />,
///     <see cref="PlaybackCoordinator" />, <see cref="DesktopMediaIntegration" />,
///     queue synchronization, quality/subtitle selection, and content sidecars
///     (video details, SponsorBlock, watch progress/resume, engagement/ratings).
/// </summary>
public sealed partial class PlayerViewModel : ObservableObject, IDesktopPlaybackController, IDisposable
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
    private AvailableVideoTracks? _currentAvailableOnlineTracks;
    private ResolvedMedia? _currentResolvedMedia;
    private bool _disposed;
    private PlayerEngagementState _engagement;
    private bool _forceOnlineVideo;
    private bool _hadSeek;
    private bool _handledResumeForCurrentVideo;
    private bool _hasMedia;
    private bool _hasRetriedCurrentItem;
    private bool _isEnded;
    private bool _isPaused = true;
    private bool _isRendererReady;
    private bool _isResolvingSource;
    private bool _isVoting;
    private DateTimeOffset _lastLocalProgressSavedAt = DateTimeOffset.MinValue;
    private string? _lastPlaybackVideoId;
    private DateTimeOffset? _lastRecoveryAt;
    private PlaybackRequest? _lastRequest;
    private bool _mergeOnlineTracksIntoNextLoad;
    private bool _pendingLoadWhenRendererReady;
    private MpvMediaSource? _pendingSourceForRenderer;
    private long _pendingSourceVersion;
    private long _playbackId;
    private bool _playbackProgressLoaded;
    private SponsorBlockSegment? _previousManualSegment;
    private CancellationTokenSource? _sidecarCts;
    private long _sidecarVersion;
    private CancellationTokenSource? _sourceCts;
    private long _sourceVersion;
    private string _sponsorBlockConfigKey;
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
        if (_dependencies.OfflineMode is not null)
            _dependencies.OfflineMode.OfflineModeChanged += OnOfflineModeChanged;
        if (_dependencies.Library is not null)
            _dependencies.Library.LibraryChanged += OnLibraryChanged;
        if (_dependencies.LiveRecording is not null)
            _dependencies.LiveRecording.RecordingChanged += OnLiveRecordingChanged;
        RefreshQueueState();
    }

    private void OnLiveRecordingChanged(object? sender, Core.Player.Live.LiveRecordingProgress progress) =>
        OnLiveRecordingUpdated(progress);

    public IMpvEngine Engine => _engine;
    public ResolvedMedia? CurrentResolvedMedia => _currentResolvedMedia;
    public AvailableVideoTracks? CurrentAvailableOnlineTracks => _currentAvailableOnlineTracks;
    public bool IsOfflineMode => _dependencies.OfflineMode?.IsOfflineMode ?? false;
    public LibraryEntry? CurrentLibraryEntry =>
        CurrentVideo is { } v ? _dependencies.Library?.TryGetPlayableEntry(v.Id) : null;
    public bool IsCurrentVideoInLibrary => CurrentLibraryEntry is not null;
    public string ActiveQuality => _activeQuality;
    private PlaybackRequest? Request { get; set; }

    public MpvState PlaybackState
    {
        get;
        private set => SetProperty(ref field, value);
    } = MpvState.Idle;

    public VideoSummary? CurrentVideo
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public int CurrentPlaylistIndex
    {
        get;
        private set => SetProperty(ref field, value);
    } = -1;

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
        get;
        private set => SetProperty(ref field, value);
    } = PlayerLoadingState.Idle;

    public PlayerAudioState Audio
    {
        get;
        private set => SetProperty(ref field, value);
    } = PlayerAudioState.Default;

    public double Speed
    {
        get;
        private set => SetProperty(ref field, value);
    } = 1.0;

    public IReadOnlyList<MpvSubtitleTrack> SubtitleTracks
    {
        get;
        private set => SetProperty(ref field, value);
    } = [];

    public IReadOnlyList<MpvAudioTrack> AudioTracks
    {
        get;
        private set => SetProperty(ref field, value);
    } = [];

    public IReadOnlyList<MpvChapter> EffectiveChapters
    {
        get;
        private set => SetProperty(ref field, value);
    } = [];

    public IReadOnlyList<SponsorBlockSegment> SponsorBlockSegments
    {
        get;
        private set => SetProperty(ref field, value);
    } = [];

    public IReadOnlyList<YouTubeReplayHeatmapSegment> ReplayHeatmap
    {
        get;
        private set => SetProperty(ref field, value);
    } = [];

    public PlayerQueueState Queue
    {
        get;
        private set => SetProperty(ref field, value);
    } = PlayerQueueState.Empty;

    public IReadOnlyList<QualityOption> QualityOptions
    {
        get;
        private set => SetProperty(ref field, value);
    } = [new("Best", "Best", false)];

    public int SelectedQualityIndex
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public PlayerVideoDetailsState VideoDetails
    {
        get;
        private set => SetProperty(ref field, value);
    } = PlayerVideoDetailsState.Empty;

    public PlayerEngagementState Engagement
    {
        get => _engagement;
        private set => SetProperty(ref _engagement, value);
    }

    public PlayerPromptState Prompt
    {
        get;
        private set => SetProperty(ref field, value);
    } = PlayerPromptState.None;

    public PlayerErrorState? Error
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsInfoPanelOpen
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsStatsOpen
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsCommentsOpen
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsQueueOpen
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
                RefreshQueueState();
        }
    }

    public bool IsFullscreen
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsChromeVisible
    {
        get;
        private set => SetProperty(ref field, value);
    } = true;

    public bool IsScrubbing
    {
        get;
        set => SetProperty(ref field, value);
    }

    private bool CanVote => !IsOfflineMode &&
                            CurrentVideo is { } v &&
                            PlaybackRequest.LooksLikeYouTubeVideoId(v.Id) &&
                            _dependencies.Session.GetCurrentSession().IsSignedIn;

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

    public void SetPaused(bool paused)
    {
        if (_disposed) return;
        _engine.SetPaused(paused);
    }

    public void Stop()
    {
        EndSession();
    }

    public void SeekRelative(double seconds)
    {
        SeekRelative(seconds, true);
    }

    public void SeekAbsolute(double seconds)
    {
        SeekAbsolute(seconds, true);
    }

    public void SetVolume(double volume)
    {
        SetVolume(volume, false);
    }

    public void SetSpeed(double speed)
    {
        SetSpeed(speed, false);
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
        if (_dependencies.OfflineMode is not null)
            _dependencies.OfflineMode.OfflineModeChanged -= OnOfflineModeChanged;
        if (_dependencies.Library is not null)
            _dependencies.Library.LibraryChanged -= OnLibraryChanged;
        if (_dependencies.LiveRecording is not null)
            _dependencies.LiveRecording.RecordingChanged -= OnLiveRecordingChanged;
        _desktopMedia?.AttachController(null);

        SaveCurrentLocalProgress(force: true);
        ResetSession(false);
        _osdState.Reset();
    }

    public event Action<OsdDisplayModel>? OsdRequested;
    public event Action<TimeSpan>? StreamDelayDetected;
    public event Action<double, bool>? SeekPerformed;
    public event Action? PlaybackStateChanged;
    public event Action? PresentRequested;
    public event Action? ReturnToShellRequested;
    public event Action? ChromeActivityRequested;
    public event Action<string>? OpenExternalLinkRequested;
    public event Action? FocusSurfaceRequested;

    // --- Presentation & Session Lifecycle ---

    public Task<string> PresentAsync(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Videos.IsDefaultOrEmpty)
            return Task.FromResult("No videos to play.");

        request = PlaybackModeRoutingService.ResolveLibraryCopies(request, _dependencies.Library, out _);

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
               string.Equals(CurrentVideo.Id, target.Id, StringComparison.Ordinal) &&
               (Request?.IsQueuePlayback ?? false) == request.IsQueuePlayback;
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
        EndSession();
        ReturnToShellRequested?.Invoke();
    }

    public void EndSession(bool stopEngine = true)
    {
        if (_disposed) return;
        SaveCurrentLocalProgress(force: true);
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

    private void Restart()
    {
        if (_disposed) return;

        if (!HasMedia)
        {
            if (Request is null || CurrentVideo is null) return;

            Error = null;
            IsEnded = false;
            _hasRetriedCurrentItem = false;
            _lastRecoveryAt = null;
            StartLoadCurrentItem();
            PlaybackStateChanged?.Invoke();

            return;
        }

        IsEnded = false;
        IsPaused = false;
        SeekAbsolute(0, true);
        _engine.SetPaused(false);
        EmitOsd(_osdState.ProcessPlayPause(false));
        PlaybackStateChanged?.Invoke();
    }

    private void SeekRelative(double seconds, bool showOsd)
    {
        if (_disposed) return;
        _engine.SeekRelative(seconds);
        if (showOsd)
            EmitOsd(_osdState.ProcessSeek((int)Math.Round(seconds)));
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
        SeekAbsolute(0, true);
        EmitOsd(_osdState.ProcessSeekToBeginning());
    }

    public void SeekToFraction(double fraction)
    {
        if (_disposed || !HasMedia || (PlaybackState.IsLive && !PlaybackState.IsDvrEnabled)) return;
        var duration = PlaybackState.Duration > TimeSpan.Zero
            ? PlaybackState.Duration
            : CurrentVideo?.Duration ?? TimeSpan.Zero;
        if (duration <= TimeSpan.Zero) return;

        var target = Math.Clamp(fraction, 0, 1) * duration.TotalSeconds;
        SeekAbsolute(target, true, true);
    }

    public void StepFrame(bool forward)
    {
        if (_disposed) return;
        _engine.StepFrame(forward);
    }

    private void SetVolume(double volume, bool showOsd)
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

    private void SetSpeed(double speed, bool showOsd)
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
        SetSpeed(Speed + delta, true);
    }

    public void PlayQueueIndex(int index)
    {
        if (_disposed) return;

        if (Request is { IsQueuePlayback: true })
        {
            PlayPlaylistIndex(index);
            return;
        }

        var videos = _dependencies.Queue.Items.Select(static i => i.Video).ToImmutableArray();
        if (index < 0 || index >= videos.Length)
            return;

        PresentAsync(new PlaybackRequest(videos, index, true)).FireAndForget(Logger);
    }

    public void PlayPlaylistIndex(int index)
    {
        if (_disposed || Request is null || index < 0 || index >= Request.Videos.Length)
            return;

        SaveCurrentLocalProgress(force: true);
        var video = Request.Videos[index];
        CurrentPlaylistIndex = index;
        CurrentVideo = video;
        OnPropertyChanged(nameof(CurrentLibraryEntry));
        OnPropertyChanged(nameof(IsCurrentVideoInLibrary));
        Error = null;
        _hasRetriedCurrentItem = false;
        _lastRecoveryAt = null;
        _currentResolvedMedia = null;
        _currentAvailableOnlineTracks = null;
        _forceOnlineVideo = false;
        _mergeOnlineTracksIntoNextLoad = false;
        _activeQuality = ResolveInitialQualityForVideo(video);

        RefreshQueueState();
        LoadSidecarsForVideo(video);
        StartLoadCurrentItem();
        PlaybackStateChanged?.Invoke();
    }

    // --- Subtitles & Quality ---

    public void SelectSubtitleTrack(long trackId, bool savePreference = true)
    {
        if (_disposed) return;

        var selected = SubtitleTracks.FirstOrDefault(t => t.Id == trackId);
        if (selected is { IsLoadedInEngine: false } && !IsOfflineMode && _currentAvailableOnlineTracks is not null)
        {
            // Selected an online-only subtitle while playing a local bundle: reload with merged online tracks
            _mergeOnlineTracksIntoNextLoad = true;
            ReloadCurrentItemPreservingPlayback(preferredSubtitleOverride: selected.Language);
            if (savePreference)
                PersistSubtitlePreference(selected.Language, true);
            return;
        }

        _engine.SelectSubtitleTrack(trackId);
        SubtitleTracks = MpvTrackParser.WithSelectedSubtitle(SubtitleTracks, trackId);

        if (!savePreference) return;
        PersistSubtitlePreference(selected?.Language, trackId != 0 && selected is not null);
    }

    private void PersistSubtitlePreference(string? language, bool enabled)
    {
        var prefs = _dependencies.Preferences.GetPreferences();
        var updated = !enabled || string.IsNullOrWhiteSpace(language)
            ? prefs with { SubtitlesEnabled = false }
            : prefs with { SubtitlesEnabled = true, PreferredSubtitleLanguage = language };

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

    public void SelectAudioTrack(long trackId)
    {
        if (_disposed || trackId == 0) return;

        var selected = AudioTracks.FirstOrDefault(t => t.Id == trackId);
        if (selected is { IsLoadedInEngine: false } && !IsOfflineMode && _currentAvailableOnlineTracks is not null)
        {
            // Selected an online-only audio track while playing a local bundle: keep local video + attach online audio
            _mergeOnlineTracksIntoNextLoad = true;
            ReloadCurrentItemPreservingPlayback(preferredAudioTrackOverride: selected.TrackId);
            return;
        }

        _engine.SelectAudioTrack(trackId);
        AudioTracks = MpvTrackParser.WithSelectedAudio(AudioTracks, trackId);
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
            SelectSubtitleTrack(0);
            EmitOsd(_osdState.ProcessSubtitles("Off"));
            return;
        }

        var preferredLang = _dependencies.Preferences.GetPreferences().PreferredSubtitleLanguage;
        var match = FindPreferredTrack(SubtitleTracks, preferredLang) ?? SubtitleTracks[0];
        SelectSubtitleTrack(match.Id);
        EmitOsd(_osdState.ProcessSubtitles(match.Label));
    }

    public void SelectQuality(QualityOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (_disposed || Request is null || CurrentVideo is not { } current)
            return;

        if (!option.IsOffline && IsOfflineMode)
            return;

        var index = CurrentPlaylistIndex;
        if (index < 0 || index >= Request.Videos.Length)
            return;

        var localEntry = _dependencies.Library?.TryGetPlayableEntry(current.Id);
        _forceOnlineVideo = !option.IsOffline;
        _activeQuality = option.Quality;

        var idxInList = FindQualityOptionIndex(QualityOptions, option.Quality, option.IsOffline);
        if (idxInList >= 0)
            SelectedQualityIndex = idxInList;

        var nextLocalPath = option.IsOffline && localEntry is not null && _dependencies.Library is not null
            ? localEntry.ResolveFilePath(_dependencies.Library.LibraryDirectory)
            : null;
        if (!string.Equals(current.LocalFilePath, nextLocalPath, StringComparison.Ordinal))
        {
            var updatedVideo = current with { LocalFilePath = nextLocalPath };
            CurrentVideo = updatedVideo;
            UpdateActiveRequest(
                Request with { Videos = Request.Videos.SetItem(index, updatedVideo), StartIndex = index }, index);
        }

        _hasRetriedCurrentItem = false;
        _lastRecoveryAt = null;
        Error = null;

        ReloadCurrentItemPreservingPlayback();
    }

    private void ReloadCurrentItemPreservingPlayback(
        string? preferredSubtitleOverride = null,
        string? preferredAudioTrackOverride = null)
    {
        var preservePosition = HasMedia ? PlaybackState.Position : (TimeSpan?)null;
        var preservePaused = HasMedia && PlaybackState.IsPaused;
        var selectedSubLang = preferredSubtitleOverride ?? SubtitleTracks.FirstOrDefault(static t => t.IsSelected)?.Language;
        var selectedAudioTrack = preferredAudioTrackOverride ?? AudioTracks.FirstOrDefault(static t => t.IsSelected)?.TrackId;

        StartLoadCurrentItem(
            startPosition: preservePosition,
            startPaused: preservePaused,
            restoreVolume: HasMedia ? Audio.Volume : null,
            restoreSpeed: HasMedia ? Speed : null,
            preferredSubtitleOverride: selectedSubLang,
            preferredAudioTrackOverride: selectedAudioTrack);
    }

    // --- UI Panels, Overlays & Navigation ---

    public void ToggleInfoPanel()
    {
        SetInfoPanelOpen(!IsInfoPanelOpen, true);
    }

    public void SetInfoPanelOpen(bool open, bool showOsd = false)
    {
        if (_disposed || (open && CurrentVideo is null)) return;
        if (IsInfoPanelOpen == open) return;
        IsInfoPanelOpen = open;
        if (showOsd) EmitOsd(_osdState.ProcessVideoInfo(open));
        if (!open && HasMedia) FocusSurfaceRequested?.Invoke();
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
        SetQueueOpen(!IsQueueOpen, true);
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

        ResetSession(Request is not null || HasMedia);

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
        OnPropertyChanged(nameof(CurrentLibraryEntry));
        OnPropertyChanged(nameof(IsCurrentVideoInLibrary));
        _currentAvailableOnlineTracks = null;
        _forceOnlineVideo = false;
        _mergeOnlineTracksIntoNextLoad = false;
        _activeQuality = ResolveInitialQualityForVideo(first);
        _playbackId = IsOfflineMode
            ? 0
            : _dependencies.PlaybackCoordinator.RegisterActivePlayback(request);

        RefreshQueueState();
        InitializeLiveStateForVideo(first);
        LoadSidecarsForVideo(first);
        var isUpcoming = first.BroadcastState == VideoBroadcastState.Upcoming;
        Loading = isUpcoming ? PlayerLoadingState.Idle : new PlayerLoadingState(true, false, 0);
        RegisterChromeActivity();
        PresentRequested?.Invoke();

        if (!isUpcoming)
        {
            // Start resolving the stream immediately so YouTube network latency overlaps with
            // GTK GLArea realization and libmpv renderer initialization.
            _pendingLoadWhenRendererReady = !_isRendererReady;
            StartLoadCurrentItem();
        }

        PlaybackStateChanged?.Invoke();
    }

    private void StartLoadCurrentItem(
        MediaResolutionMode mode = MediaResolutionMode.Standard,
        TimeSpan? initialDelay = null,
        TimeSpan? startPosition = null,
        bool startPaused = false,
        double? restoreVolume = null,
        double? restoreSpeed = null,
        string? preferredSubtitleOverride = null,
        string? preferredAudioTrackOverride = null)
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
        var localBundle = _dependencies.Library?.TryGetPlayableEntry(video.Id);
        var options = new PlaybackSourceOptions(
            _activeQuality,
            prefs,
            !ShouldAutoAdvance(),
            mode,
            initialDelay,
            startPosition,
            startPaused,
            restoreVolume,
            restoreSpeed,
            preferredSubtitleOverride,
            preferredAudioTrackOverride,
            IsOfflineMode,
            localBundle,
            _dependencies.Library?.LibraryDirectory,
            _forceOnlineVideo,
            _mergeOnlineTracksIntoNextLoad && !IsOfflineMode ? _currentAvailableOnlineTracks : null);

        _sourceLoader.PreloadUpcoming(Request.Videos, CurrentPlaylistIndex, IsOfflineMode);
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
                    if (resolved is not null)
                        ApplyResolvedLiveMedia(resolved);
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
        if (Request is null && state is { HasMedia: false, IsLoading: false })
            return;

        var previousPosition = PlaybackState.Position;
        var wasEnded = IsEnded;
        PlaybackState = state;
        HasMedia = state.HasMedia;
        if (!IsScrubbing)
            IsPaused = state.IsPaused;
        IsEnded = state is { HasMedia: true, IsEofReached: true };

        Audio = new PlayerAudioState(state.Volume, state.IsMuted);
        Speed = state.Speed;
        SubtitleTracks = MergeTrackListsWithOfflineAnnotations(state.SubtitleTracks);
        AudioTracks = MergeAudioTracksWithOfflineAnnotations(state.AudioTracks);
        UpdateEffectiveChapters();
        UpdateLoadingState();

        if (!IsOfflineMode && Request is not null && state.HasMedia && _playbackId != 0)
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
            SaveCurrentLocalProgress(force: state.IsPaused && !_wasPaused || state.IsEofReached);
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
                    var selectedAudioTrack = AudioTracks.FirstOrDefault(static t => t.IsSelected)?.TrackId;
                    StartLoadCurrentItem(
                        plan.Mode,
                        plan.RetryDelay,
                        hadMedia ? PlaybackState.Position : null,
                        hadMedia && PlaybackState.IsPaused,
                        hadMedia ? Audio.Volume : null,
                        hadMedia ? Speed : null,
                        selectedSubLang,
                        selectedAudioTrack);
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
        CancelLiveTasks();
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
            if (_disposed)
                return;

            if (Request is not { IsQueuePlayback: true })
            {
                RefreshQueueState();
                return;
            }

            var newVideos = _dependencies.Queue.Items.Select(static i => i.Video).ToImmutableArray();
            if (newVideos.SequenceEqual(Request.Videos))
            {
                RefreshQueueState();
                return;
            }

            if (newVideos.IsDefaultOrEmpty)
            {
                EndSession();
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
                UpdateActiveRequest(new PlaybackRequest(newVideos, nextIndex, true), nextIndex);
                PlayPlaylistIndex(nextIndex);
                return;
            }

            UpdateActiveRequest(new PlaybackRequest(newVideos, matchedIndex, true), matchedIndex);
            CurrentPlaylistIndex = matchedIndex;
            CurrentVideo = newVideos[matchedIndex];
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
        var isQueuePlayback = Request?.IsQueuePlayback ?? false;
        var count = Request?.Videos.Length ?? 0;
        var idx = CurrentPlaylistIndex;
        var queueItemCount = _dependencies.Queue.Items.Count;
        Queue = new PlayerQueueState(
            count,
            isQueuePlayback ? idx : -1,
            count > 1 && idx > 0,
            count > 1 && idx >= 0 && idx < count - 1,
            IsQueueOpen,
            isQueuePlayback,
            queueItemCount);
    }

    private bool ShouldAutoAdvance()
    {
        return Request is not null &&
               _dependencies.Preferences.GetPreferences().AutoAdvanceNextVideo &&
               CurrentPlaylistIndex >= 0 &&
               CurrentPlaylistIndex + 1 < Request.Videos.Length;
    }

    private void UpdateActiveRequest(PlaybackRequest updatedRequest, int playlistIndex, bool syncDesktopMedia = false)
    {
        Request = updatedRequest;
        _lastRequest = updatedRequest;
        if (_playbackId != 0)
            _dependencies.PlaybackCoordinator.UpdateActivePlaybackQueue(_playbackId, updatedRequest, playlistIndex);
        if (syncDesktopMedia && HasMedia)
            _desktopMedia?.UpdatePlayback(updatedRequest, playlistIndex, PlaybackState);
    }

    private void ResetSession(bool stopEngine)
    {
        CancelSourceLoad();
        CancelSidecarLoads();
        CancelLiveTasks();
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
        Live = PlayerLiveState.None;
        ChatDisplayMode = LiveChatDisplayMode.Off;
        ActiveRecording = null;
        Loading = PlayerLoadingState.Idle;
        Error = null;
        Prompt = PlayerPromptState.None;
        SponsorBlockSegments = [];
        ReplayHeatmap = [];
        SubtitleTracks = [];
        AudioTracks = [];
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

        return tracks.FirstOrDefault(track => MpvTrackParser.SubtitleLanguageMatches(track.Language, trimmed));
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