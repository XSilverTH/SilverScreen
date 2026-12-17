using System.Collections.Immutable;
using Adw;
using Giral;
using GObject;
using Gtk;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Player.Comments;
using SilverScreen.Player.RichText;
using SilverScreen.Queue;
using Window = Gtk.Window;

namespace SilverScreen.Player;

internal interface IEmbeddedPlayerPresenter
{
    bool HasMedia { get; }
    bool IsPaused { get; }
    Task<string> PresentAsync(PlaybackRequest request);
    event EventHandler? PlaybackStateChanged;
    Task TogglePauseAsync();
}

/// <summary>
///     Declaratively composed embedded player view owning a feature-scoped <see cref="IFeatureScope" />
///     for playback services (<see cref="LibMpvPlayer" />, <see cref="PlaybackSession" />,
///     <see cref="DesktopMediaIntegration" />, <see cref="PlayerLinkRouter" />, <see cref="CommentsViewModel" />)
///     and declaring all 20 playback commands/shortcuts via Giral's unified <see cref="ActionAttribute" /> system.
/// </summary>
[View(Composable = true, Lazy = true)]
public sealed partial class EmbeddedPlayerView(
    INavigationService navigation,
    PlayerDependencies dependencies,
    PlayerFeatureBridge bridge,
    LibMpvPlayer player,
    PlaybackSession session,
    QueueViewModel queueViewModel)
    : View<OverlaySplitView>, IFeatureScope, IEmbeddedPlayerPresenter
{
    private static readonly ILogger Logger = Log.ForContext<EmbeddedPlayerView>();

    private PlayerChromeController? _chrome;
    private VideoSummary? _failedVideo;
    private PlaybackRequest? _lastPlaybackRequest;
    private LibMpvPlaybackState? _lastState;
    private PlaybackRequest? _loadedRequest;
    private bool _syncingQueue;

    private PlayerSurfaceView Surface => (PlayerSurfaceView)SurfaceHost.MountedView!;
    private PlayerLoadingView Loading => (PlayerLoadingView)LoadingHost.MountedView!;
    private PlayerErrorView Error => (PlayerErrorView)ErrorHost.MountedView!;
    private PlayerHeaderBarView HeaderBar => (PlayerHeaderBarView)HeaderBarHost.MountedView!;
    private PlayerCenterControlsView CenterControls => (PlayerCenterControlsView)CenterControlsHost.MountedView!;
    private PlayerControlsBarView ControlsBar => (PlayerControlsBarView)ControlsBarHost.MountedView!;
    private PlayerTimelineView Timeline => ControlsBar.Timeline!;
    private PlayerStatsView Stats => (PlayerStatsView)StatsHost.MountedView!;
    private PlayerInfoPanelView InfoPanel => (PlayerInfoPanelView)InfoPanelHost.MountedView!;
    private PlayerCommentsCueView CommentsCue => (PlayerCommentsCueView)CommentsCueHost.MountedView!;
    private PlayerPromptStackView PromptStack => (PlayerPromptStackView)PromptStackHost.MountedView!;
    private PlayerOsdView Osd => (PlayerOsdView)OsdHost.MountedView!;
    private CommentsView Comments => (CommentsView)CommentsSidebarHost.MountedView!;
    private QueueView PlayerQueue => (QueueView)PlayerQueueSidebarHost.MountedView!;
    private double CurrentVolume => _lastState?.Volume ?? 100.0;
    private bool CurrentMuted => _lastState?.IsMuted ?? false;
    private double CurrentSpeed => _lastState?.Speed ?? 1.0;

    public bool HasMedia => session.HasMedia;
    public bool IsPaused { get; private set; } = true;

    public event EventHandler? PlaybackStateChanged;

    // --- Playback Presentation ---

    public Task<string> PresentAsync(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Videos.Length == 0) return Task.FromResult("No videos to play.");

        request = ResolveUnsetLocalPaths(request);

        var validationError = ValidatePlaybackRequest(request);
        if (validationError is not null)
        {
            Logger.Warning("Playback request rejected: {Error}", validationError);
            return Task.FromResult(validationError);
        }

        if (!player.IsAvailable)
            return Task.FromResult(player.AvailabilityError ?? RuntimeDependencyGuidance.LibMpvUnavailable);

        ViewAsync.Post(() =>
        {
            if (IsRetired) return;

            if (session.IsSameVideoPlaying(request))
            {
                PresentPlayer();
                if (session.HasMedia)
                    Surface.GrabFocus();
                else
                    Root.GrabFocus();
                return;
            }

            EndSession(true);
            _loadedRequest = null;
            _lastPlaybackRequest = request;
            session.Start(request);
            var activeRequest = session.Request ?? request;
            _syncingQueue = true;
            try
            {
                dependencies.Queue.Replace(activeRequest.Videos);
            }
            finally
            {
                _syncingQueue = false;
            }

            var startIndex = activeRequest.EffectiveStartIndex;
            queueViewModel.SetCurrentPlayingIndex(startIndex);
            var first = session.CurrentVideo ?? activeRequest.Videos[startIndex];
            _failedVideo = null;
            _lastPlaybackRequest = activeRequest;
            Error.ClearError();
            Timeline.Reset();
            Timeline.SetExpectedMedia(first.Duration, false);
            InfoPanel.SetVideo(first);
            SetLoading(true);
            _chrome?.RegisterActivity();
            ControlsBar.SetVolume(100);
            ControlsBar.SetSpeed(1);
            var firstLocalEntry = dependencies.Library?.TryGetPlayableEntry(first.Id);
            ControlsBar.LoadQualityTracks(first.Id,
                dependencies.Preferences.GetPreferences().Quality.ToPersistedString(),
                firstLocalEntry, !string.IsNullOrWhiteSpace(first.LocalFilePath));
            HeaderBar.UpdateCurrentVideo(first);
            ControlsBar.SetQueueControls(request.Videos.Length > 1, startIndex > 0,
                startIndex < request.Videos.Length - 1, PlayerQueueSplitView.ShowSidebar);
            PresentPlayer();
            Root.GrabFocus();

            if (!Surface.IsRendererReady) Surface.MakeCurrent();
            if (!Surface.IsRendererReady || ReferenceEquals(_loadedRequest, request)) return;
            _loadedRequest = request;
            player.Load(request, dependencies.Preferences.GetPreferences());
        });

        return Task.FromResult("Opening embedded player.");
    }

    public Task TogglePauseAsync()
    {
        player.TogglePause();
        IsPaused = !IsPaused;
        return Task.CompletedTask;
    }

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<PlayerFeatureBridge>();
        services.AddScoped<LibMpvPlayer>(static sp =>
        {
            var dispatcher = sp.GetRequiredService<IUiDispatcher>();
            var resolver = sp.GetRequiredService<IYouTubeMediaResolver>();
            return new LibMpvPlayer(action =>
            {
                try
                {
                    dispatcher.Post(action);
                }
                catch (InvalidOperationException)
                {
                    // UI dispatcher stopping during shutdown.
                }
            }, resolver);
        });
        services.AddScoped<DesktopMediaIntegration>(static sp =>
        {
            var featureBridge = sp.GetRequiredService<PlayerFeatureBridge>();
            return new DesktopMediaIntegration(
                sp.GetRequiredService<LibMpvPlayer>(),
                () => featureBridge.PresentPlayer(),
                () => featureBridge.GetHostWindow(),
                sp.GetRequiredService<IUiDispatcher>());
        });
        services.AddScoped<PlaybackSession>(static sp =>
            new PlaybackSession(
                sp.GetRequiredService<PlayerDependencies>(),
                sp.GetRequiredService<DesktopMediaIntegration>()));
        services.AddScoped<PlayerLinkRouter>(static sp =>
        {
            var mpv = sp.GetRequiredService<LibMpvPlayer>();
            var featureBridge = sp.GetRequiredService<PlayerFeatureBridge>();
            var nav = sp.GetRequiredService<INavigationService>();
            return new PlayerLinkRouter(
                pos => mpv.SeekAbsolute(pos),
                v => featureBridge.PlayVideoRequested?.Invoke(v),
                (url, name) => nav.NavigateToChannel(url, name),
                tag => nav.NavigateToSearch("#" + tag),
                url => featureBridge.OpenExternalLink(url));
        });
        services.AddScoped<CommentsViewModel>(static sp =>
            new CommentsViewModel(
                sp.GetRequiredService<IYouTubeCommentService>(),
                sp.GetRequiredService<IPreferencesService>()));
        services.AddScoped<QueueViewModel>(static sp =>
            new QueueViewModel(
                sp.GetRequiredService<IQueueService>(),
                new EmbeddedPlayerPlaybackBridge(sp.GetRequiredService<PlayerFeatureBridge>()),
                sp.GetRequiredService<IPreferencesService>(),
                sp.GetService<IDownloadService>(),
                sp.GetService<INotificationService>()));
    }

    protected override void OnInitialized()
    {
        bridge.GetHostWindow = () => Root.GetRoot() as Window;
        bridge.PresentPlayer = PresentPlayer;
        bridge.ReturnToShell = ReturnToShell;
        bridge.RegisterChromeActivity = () => _chrome?.RegisterActivity();
        bridge.CloseComments = CloseComments;
        bridge.OpenExternalLink = OpenExternalLink;
        bridge.PresentRequestAsync = PresentAsync;
        bridge.PlayVideoRequested = v => PresentAsync(new PlaybackRequest([v])).FireAndForget(Logger);

        PlayerQueue.TrackJumpRequested = idx =>
        {
            if (session.Request is { } req && idx >= 0 && idx < req.Videos.Length)
                player.PlayPlaylistIndex(idx);
        };
        PlayerQueue.CloseRequested += (_, _) => CloseQueue();

        // Mount the bottom-edge info cue separately from the full-screen InfoPanel backdrop
        var infoCueWidget = InfoPanel.CueWidget;
        PlayerOverlay.AddOverlay(infoCueWidget);
        Lifetime.OnRetire(() =>
        {
            if (infoCueWidget.GetParent() == PlayerOverlay)
                PlayerOverlay.RemoveOverlay(infoCueWidget);
        });

        // Chrome auto-hide controller
        _chrome = new PlayerChromeController(
            Lifetime,
            ViewAsync,
            Root,
            HeaderBarHost,
            CenterControlsHost,
            ControlsBarHost,
            () => ControlsBar.IsPopoverOpen || InfoPanel.IsOpen || HeaderBar.IsPopoverOpen || Timeline.IsScrubbing,
            null,
            (x, y) =>
            {
                var h = Root.GetAllocatedHeight();
                var w = Root.GetAllocatedWidth();
                InfoPanel.UpdatePointer(x, y, w, h, session.HasMedia);
                CommentsCue.UpdatePointer(x, y, w, h, Root.ShowSidebar, session.HasMedia);
            },
            visible =>
            {
                Osd.SetChromeVisible(visible);
                if (!visible || _lastState is not { } st) return;
                Timeline.UpdatePosition(st);
            });

        // Number keys 1-4 page through Stats for Nerds only while stats overlay is open
        var statsKeyController = EventControllerKey.New();
        statsKeyController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onStatsKey =
            (_, args) => Stats.IsOpen && Stats.HandleKeyPress(args.Keyval);
        statsKeyController.OnKeyPressed += onStatsKey;
        Root.AddController(statsKeyController);
        Lifetime.OnRetire(() =>
        {
            statsKeyController.OnKeyPressed -= onStatsKey;
            Root.RemoveController(statsKeyController);
        });

        WireEvents();
    }

    // --- Unified Player Commands (single source of truth for Blueprint buttons, shortcuts, & Adw.ShortcutsDialog) ---

    [Action("view.toggle-pause",
        ShortcutId = SilverScreenCommands.TogglePause,
        Title = "Play / Pause",
        Category = "Playback",
        CategoryOrder = 20,
        Order = 1,
        Shortcut = "space|k",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteTogglePause()
    {
        player.TogglePause();
        Osd.ShowPlayPause(!(_lastState?.IsPaused ?? IsPaused));
    }

    [Action("view.seek-backward",
        ShortcutId = SilverScreenCommands.SeekBackward,
        Title = "Seek backward 10 s",
        Category = "Seeking",
        CategoryOrder = 30,
        Order = 1,
        Shortcut = "j|Left",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSeekBackward()
    {
        player.SeekRelative(-10);
        Osd.ShowSeek(-10);
    }

    [Action("view.seek-forward",
        ShortcutId = SilverScreenCommands.SeekForward,
        Title = "Seek forward 10 s",
        Category = "Seeking",
        CategoryOrder = 30,
        Order = 2,
        Shortcut = "l|Right",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSeekForward()
    {
        player.SeekRelative(10);
        Osd.ShowSeek(10);
    }

    [Action("view.step-frame-backward",
        ShortcutId = SilverScreenCommands.StepFrameBackward,
        Title = "Step frame backward",
        Category = "Seeking",
        CategoryOrder = 30,
        Order = 3,
        Shortcut = "comma|less",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteStepFrameBackward()
    {
        player.StepFrame(false);
    }

    [Action("view.step-frame-forward",
        ShortcutId = SilverScreenCommands.StepFrameForward,
        Title = "Step frame forward",
        Category = "Seeking",
        CategoryOrder = 30,
        Order = 4,
        Shortcut = "period|greater",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteStepFrameForward()
    {
        player.StepFrame(true);
    }

    [Action("view.seek-beginning",
        ShortcutId = SilverScreenCommands.SeekToBeginning,
        Title = "Jump to beginning",
        Category = "Seeking",
        CategoryOrder = 30,
        Order = 5,
        Shortcut = "0|KP_0",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSeekToBeginning()
    {
        Timeline.SeekAbsolute(0);
        Osd.ShowSeekToBeginning();
    }

    [Action("view.toggle-mute",
        ShortcutId = SilverScreenCommands.ToggleMute,
        Title = "Mute / Unmute",
        Category = "Volume",
        CategoryOrder = 40,
        Order = 1,
        Shortcut = "m",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleMute()
    {
        player.ToggleMute();
        Osd.ShowVolume(CurrentVolume, !CurrentMuted);
    }

    [Action("view.volume-up",
        ShortcutId = SilverScreenCommands.VolumeUp,
        Title = "Volume up",
        Category = "Volume",
        CategoryOrder = 40,
        Order = 2,
        Shortcut = "Up",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteVolumeUp()
    {
        var vol = Math.Clamp(CurrentVolume + 5, 0, 100);
        player.AdjustVolume(5);
        ControlsBar.SetVolume(vol);
        Osd.ShowVolume(vol, false);
    }

    [Action("view.volume-down",
        ShortcutId = SilverScreenCommands.VolumeDown,
        Title = "Volume down",
        Category = "Volume",
        CategoryOrder = 40,
        Order = 3,
        Shortcut = "Down",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteVolumeDown()
    {
        var vol = Math.Clamp(CurrentVolume - 5, 0, 100);
        player.AdjustVolume(-5);
        ControlsBar.SetVolume(vol);
        Osd.ShowVolume(vol, false);
    }

    [Action("view.speed-decrease",
        ShortcutId = SilverScreenCommands.SpeedDecrease,
        Title = "Decrease playback speed",
        Category = "Playback",
        CategoryOrder = 20,
        Order = 4,
        Shortcut = "bracketleft|braceleft",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSpeedDecrease()
    {
        var speed = Math.Clamp(CurrentSpeed - 0.25, 0.25, 4.0);
        player.SetSpeed(speed);
        ControlsBar.SetSpeed(speed);
        Osd.ShowSpeed(speed);
    }

    [Action("view.speed-increase",
        ShortcutId = SilverScreenCommands.SpeedIncrease,
        Title = "Increase playback speed",
        Category = "Playback",
        CategoryOrder = 20,
        Order = 5,
        Shortcut = "bracketright|braceright",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSpeedIncrease()
    {
        var speed = Math.Clamp(CurrentSpeed + 0.25, 0.25, 4.0);
        player.SetSpeed(speed);
        ControlsBar.SetSpeed(speed);
        Osd.ShowSpeed(speed);
    }

    [Action("view.next-video",
        ShortcutId = SilverScreenCommands.NextVideo,
        Title = "Next video",
        Category = "Playback",
        CategoryOrder = 20,
        Order = 2,
        Shortcut = "n",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteNextVideo()
    {
        player.MovePlaylist(true);
        Osd.ShowNextVideo();
    }

    [Action("view.previous-video",
        ShortcutId = SilverScreenCommands.PreviousVideo,
        Title = "Previous video",
        Category = "Playback",
        CategoryOrder = 20,
        Order = 3,
        Shortcut = "p",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecutePreviousVideo()
    {
        player.MovePlaylist(false);
        Osd.ShowPreviousVideo();
    }

    [Action("view.preferred-subtitle",
        ShortcutId = SilverScreenCommands.PreferredSubtitle,
        Title = "Toggle preferred subtitles",
        Category = "Volume",
        CategoryOrder = 40,
        Order = 4,
        Shortcut = "c",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecutePreferredSubtitle()
    {
        var sub = ControlsBar.ShowPreferredSubtitle();
        Osd.ShowSubtitles(sub);
    }

    [Action("view.resume-or-skip",
        ShortcutId = SilverScreenCommands.ResumeOrSkip,
        Title = "Resume playback or skip segment",
        Category = "Playback",
        CategoryOrder = 20,
        Order = 6,
        Shortcut = "Return|KP_Enter",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteResumeOrSkip()
    {
        if (PromptStack.TryConsumeSeekPrompt(out var pos))
        {
            Timeline.SeekAbsolute(pos.TotalSeconds);
            Osd.ShowSeek((int)pos.TotalSeconds);
        }
        else if (session.TryResume())
        {
            Osd.ShowResumed();
        }
        else if (session.TrySkipManualSegment())
        {
            Osd.ShowSkippedSponsor();
        }
    }

    [Action("view.toggle-fullscreen",
        ShortcutId = SilverScreenCommands.ToggleFullscreen,
        Title = "Toggle fullscreen",
        Category = "Player appearance",
        CategoryOrder = 50,
        Order = 1,
        Shortcut = "f",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleFullscreen()
    {
        var isFs = ToggleFullscreen();
        Osd.ShowFullscreen(isFs);
    }

    [Action("view.toggle-video-info",
        ShortcutId = SilverScreenCommands.ToggleVideoInfo,
        Title = "Video information",
        Category = "Player appearance",
        CategoryOrder = 50,
        Order = 2,
        Shortcut = "d",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleVideoInfo()
    {
        InfoPanel.Toggle(session.CurrentVideo);
        Osd.ShowVideoInfo(InfoPanel.IsOpen);
    }

    [Action("view.toggle-stats",
        ShortcutId = SilverScreenCommands.ToggleStats,
        Title = "Playback statistics",
        Category = "Player appearance",
        CategoryOrder = 50,
        Order = 3,
        Shortcut = "i",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleStats()
    {
        Stats.Toggle();
    }

    [Action("view.return-to-shell",
        ShortcutId = SilverScreenCommands.ReturnToShell,
        Title = "Return to browsing",
        Category = "Player appearance",
        CategoryOrder = 50,
        Order = 4,
        Shortcut = "Escape",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteReturnToShell()
    {
        if (Stats.IsOpen) Stats.Close();
        else if (Timeline.IsScrubbing) Timeline.CancelScrubbing();
        else if (ControlsBar.IsQueueActive) ControlsBar.SetQueueActive(false);
        else if (Root.ShowSidebar) CloseComments();
        else if (InfoPanel.IsOpen) InfoPanel.Close();
        else ReturnToShell();
    }

    [Action("view.toggle-player-queue",
        ShortcutId = SilverScreenCommands.TogglePlayerQueue,
        Title = "Toggle player queue",
        Category = "Queue and playlists",
        CategoryOrder = 60,
        Order = 2,
        Shortcut = "q",
        ActiveOnly = true,
        AllowBareKeys = true,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteTogglePlayerQueue()
    {
        ControlsBar.ToggleQueue();
        Osd.ShowQueue(ControlsBar.IsQueueActive);
    }

    private void WireEvents()
    {
        Surface.Realized += OnSurfaceRealized;
        Surface.PlaybackFailed += OnPlaybackFailed;
        ControlsBar.VolumeChanged += OnVolumeChanged;
        ControlsBar.SpeedChanged += OnSpeedChanged;
        ControlsBar.QueueToggled += OnQueueToggled;
        ControlsBar.QualityOptionSelected += OnQualityOptionSelected;
        CommentsCue.CueClicked += OnCommentsCueClicked;
        InfoPanel.Closed += OnInfoPanelClosed;
        PromptStack.SeekRequested += OnPromptSeekRequested;
        Error.RetryRequested += OnErrorRetryRequested;
        Error.BrowserRequested += OnErrorBrowserRequested;

        session.SeekRequested += OnSessionSeekRequested;
        session.VideoChanged += OnSessionVideoChanged;
        session.VideoMetadataUpdated += OnSessionVideoMetadataUpdated;
        session.SessionEnded += OnSessionEnded;
        session.Failed += OnSessionFailed;
        player.StateChanged += OnStateChanged;
        player.PlaybackFailed += OnPlaybackFailed;
        dependencies.Queue.Changed += OnQueueChanged;
        dependencies.Preferences.PreferencesChanged += OnPreferencesChanged;

        Lifetime.OnRetire(() =>
        {
            session.SeekRequested -= OnSessionSeekRequested;
            session.VideoChanged -= OnSessionVideoChanged;
            session.VideoMetadataUpdated -= OnSessionVideoMetadataUpdated;
            session.SessionEnded -= OnSessionEnded;
            session.Failed -= OnSessionFailed;
            player.StateChanged -= OnStateChanged;
            player.PlaybackFailed -= OnPlaybackFailed;
            dependencies.Queue.Changed -= OnQueueChanged;
            dependencies.Preferences.PreferencesChanged -= OnPreferencesChanged;
            PlaybackStateChanged = null;
        });
    }

    private void OnVolumeChanged(object? sender, double volume)
    {
        player.SetVolume(volume);
    }

    private void OnSpeedChanged(object? sender, double speed)
    {
        player.SetSpeed(speed);
    }

    private void OnQueueToggled(object? sender, bool open)
    {
        PlayerQueueSplitView.ShowSidebar = open;
    }

    private void OnQualityOptionSelected(object? sender, QualitySelectionOption option)
    {
        SwitchCurrentVideoQuality(option);
    }

    private void OnCommentsCueClicked(object? sender, EventArgs e)
    {
        Root.ShowSidebar = true;
    }

    private void OnInfoPanelClosed(object? sender, EventArgs e)
    {
        if (session.HasMedia) Surface.GrabFocus();
    }

    private void OnPromptSeekRequested(object? sender, TimeSpan pos)
    {
        Timeline.SeekAbsolute(pos.TotalSeconds);
        Osd.ShowSeek((int)pos.TotalSeconds);
    }

    private void OnErrorRetryRequested(object? sender, EventArgs e)
    {
        if (_lastPlaybackRequest is not null)
            PresentAsync(_lastPlaybackRequest).FireAndForget(Logger);
    }

    private void OnErrorBrowserRequested(object? sender, EventArgs e)
    {
        OpenBrowser();
    }

    private void OnSessionSeekRequested(double positionSeconds, bool exact)
    {
        Timeline.SeekAbsolute(positionSeconds, exact);
    }

    private void PresentPlayer()
    {
        navigation.NavigateToPlayer();
        if (dependencies.Preferences.GetPreferences().OpenInFullscreen && Root.GetRoot() is Window w)
            w.Fullscreen();
    }

    private void ReturnToShell()
    {
        EndSession(true);
        if (Root.GetRoot() is Window w) w.Unfullscreen();
        if (!navigation.GoBack()) navigation.NavigateTo(NavigationPage.Home);
    }

    private bool ToggleFullscreen()
    {
        if (Root.GetRoot() is not Window w) return false;
        var fs = !w.Fullscreened;
        if (fs) w.Fullscreen();
        else w.Unfullscreen();
        HeaderBar.SetFullscreen(fs);
        return fs;
    }

    private void CloseComments()
    {
        Root.ShowSidebar = false;
        if (session.HasMedia) Surface.GrabFocus();
    }

    private void CloseQueue()
    {
        PlayerQueueSplitView.ShowSidebar = false;
        if (session.HasMedia) Surface.GrabFocus();
    }

    private void OpenBrowser()
    {
        var url = _failedVideo is { } v ? v.WatchUrl ?? PlaybackRequest.BuildWatchUrl(v.Id) : null;
        if (!string.IsNullOrWhiteSpace(url)) OpenExternalLink(url);
    }

    private void OpenExternalLink(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                Launcher.LaunchAsync(uri).FireAndForget(Logger);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to open link");
        }
    }

    private void OnSurfaceRealized(object? sender, EventArgs e)
    {
        if (session.Request is null || ReferenceEquals(_loadedRequest, session.Request)) return;
        _loadedRequest = session.Request;
        player.Load(session.Request, dependencies.Preferences.GetPreferences());
    }

    private void OnStateChanged(object? sender, LibMpvPlaybackState state)
    {
        var isIdle = state is { PlaylistIndex: < 0, HasMedia: false, IsLoading: false };
        if (isIdle && session.Request is not null)
            return;

        _lastState = state;
        if (!Timeline.IsScrubbing)
            IsPaused = state.IsPaused;
        session.UpdatePlayback(state);
        var count = isIdle ? 0 : dependencies.Queue.Items.Count;

        var chromeVisible = _chrome?.ControlsVisible ?? true;
        if (!Timeline.IsScrubbing)
            CenterControls.SetPlaybackState(state is { HasMedia: true, IsPaused: false });
        Timeline.UpdatePosition(state, chromeVisible);
        ControlsBar.SetVolume(state.Volume);
        ControlsBar.SetSpeed(state.Speed);
        ControlsBar.UpdateSubtitleTracks(state.SubtitleTracks, true);
        SetLoading(state.IsLoading, state.IsBuffering, state.BufferingPercent);
        ControlsBar.SetQueueControls(count > 1, state.PlaylistIndex > 0, state.PlaylistIndex < count - 1,
            PlayerQueueSplitView.ShowSidebar);

        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetLoading(bool isLoading, bool isBuffering = false, int bufferingPercent = 0)
    {
        CenterControls.SetLoading(isLoading);
        if (isLoading) Loading.SetLoading(true);
        else if (isBuffering) Loading.SetBuffering(true, bufferingPercent);
        else Loading.Reset();
    }

    private void OnSessionVideoChanged(VideoSummary video, int playlistIndex)
    {
        queueViewModel.SetCurrentPlayingIndex(playlistIndex);
        InfoPanel.SetVideo(video);
        ControlsBar.SetMetadata(video.Title, video.ChannelName, video.ChannelUrl);
        Timeline.SetExpectedMedia(video.Duration, false);
        var localEntry = dependencies.Library?.TryGetPlayableEntry(video.Id);
        var isPlayingLocal = !string.IsNullOrWhiteSpace(video.LocalFilePath);
        ControlsBar.LoadQualityTracks(video.Id,
            dependencies.Preferences.GetPreferences().Quality.ToPersistedString(),
            localEntry, isPlayingLocal);
        HeaderBar.UpdateCurrentVideo(video);
        Comments.SetVideo(video.Id);
        if (Root.ShowSidebar) Comments.EnsureLoaded();
    }

    private void OnSessionVideoMetadataUpdated(VideoSummary video, YouTubeVideoDetails details)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired || !string.Equals(session.CurrentVideo?.Id, video.Id, StringComparison.Ordinal))
                return;

            ControlsBar.SetMetadata(video.Title, video.ChannelName, video.ChannelUrl);
            HeaderBar.UpdateCurrentVideo(video);
            InfoPanel.UpdateVideoMetadata(video);

            if (!session.HasMedia)
                Timeline.SetExpectedMedia(video.Duration, details.IsLive);

            if (session.Request is { } updatedRequest)
            {
                _lastPlaybackRequest = updatedRequest;
                if (!dependencies.Queue.Items.Select(static i => i.Video).SequenceEqual(updatedRequest.Videos))
                {
                    _syncingQueue = true;
                    try
                    {
                        dependencies.Queue.Replace(updatedRequest.Videos);
                    }
                    finally
                    {
                        _syncingQueue = false;
                    }
                }
            }
        });
    }

    private void OnPlaybackFailed(object? sender, string detail)
    {
        session.Fail(detail);
    }

    private void OnSessionFailed(string detail)
    {
        Logger.Error("Embedded playback failed: {Detail}", detail);
        _failedVideo = session.CurrentVideo ??
                       GetSelectedVideo(_loadedRequest) ?? GetSelectedVideo(_lastPlaybackRequest);
        SetLoading(false);
        Error.ShowError(detail, _failedVideo);
        ControlsBar.SetMetadata(Error.CurrentErrorInfo?.Title ?? "Playback Error",
            Error.CurrentErrorInfo?.Message ?? detail, null);
        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSessionEnded()
    {
        Timeline.Reset();
        Osd.HideImmediate();
        Stats.Close();
        Error.ClearError();
        SetLoading(false);
        InfoPanel.SetVideo(null);
        ControlsBar.SetQueueControls(false, false, false, false);
        CommentsCue.Hide();
        HeaderBar.UpdateCurrentVideo(null);
        _loadedRequest = null;
        queueViewModel.SetCurrentPlayingIndex(-1);
        Comments.SetVideo(null);
        CloseComments();
        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnQueueChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired || _syncingQueue || session.Request is null) return;

            var currentVideos = session.Request.Videos;
            var newVideos = dependencies.Queue.Items.Select(static i => i.Video).ToImmutableArray();
            if (newVideos.SequenceEqual(currentVideos)) return;

            if (newVideos.IsDefaultOrEmpty)
            {
                EndSession(true);
                return;
            }

            session.UpdateQueue(newVideos);
            if (session.Request is { } updatedRequest)
            {
                player.UpdatePlaylistRequest(updatedRequest);
                _loadedRequest = updatedRequest;
            }

            var count = newVideos.Length;
            var idx = session.CurrentPlaylistIndex;
            ControlsBar.SetQueueControls(count > 1, idx > 0, idx < count - 1, PlayerQueueSplitView.ShowSidebar);
        });
    }

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        player.UpdatePreferences(preferences);
    }

    private void EndSession(bool stop)
    {
        session.EndSession();
        if (stop) player.Stop();
        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCommentsSidebarToggled()
    {
        if (!Root.ShowSidebar) return;
        CommentsCue.Hide();
        Comments.EnsureLoaded();
    }

    private void OnQueueSidebarToggled()
    {
        var count = dependencies.Queue.Items.Count;
        var idx = session.CurrentPlaylistIndex;
        ControlsBar.SetQueueControls(count > 1, idx > 0, idx < count - 1, PlayerQueueSplitView.ShowSidebar);
    }

    private PlaybackRequest ResolveUnsetLocalPaths(PlaybackRequest request)
    {
        var library = dependencies.Library;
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

    private void SwitchCurrentVideoQuality(QualitySelectionOption option)
    {
        if (session.Request is null || session.CurrentVideo is not { } current)
            return;

        var index = session.CurrentPlaylistIndex;
        if (index < 0 || index >= session.Request.Videos.Length)
            return;

        string? nextLocalPath = null;
        if (option.IsOffline)
        {
            nextLocalPath = dependencies.Library?.TryGetPlayableEntry(current.Id)
                ?.ResolveFilePath(dependencies.Library.LibraryDirectory);
            if (string.IsNullOrWhiteSpace(nextLocalPath))
                return;
        }

        if (!string.Equals(current.LocalFilePath, nextLocalPath, StringComparison.Ordinal))
        {
            var videos = session.Request.Videos.ToArray();
            videos[index] = current with { LocalFilePath = nextLocalPath };
            var updatedRequest = new PlaybackRequest([.. videos], index);
            _syncingQueue = true;
            try
            {
                dependencies.Queue.Replace(updatedRequest.Videos);
            }
            finally
            {
                _syncingQueue = false;
            }

            session.UpdateQueue(updatedRequest.Videos);
            player.UpdatePlaylistRequest(updatedRequest);
            _loadedRequest = updatedRequest;
        }

        ControlsBar.LoadQualityTracks(
            current.Id,
            option.Quality,
            dependencies.Library?.TryGetPlayableEntry(current.Id),
            option.IsOffline);
        player.SetQuality(option.Quality);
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