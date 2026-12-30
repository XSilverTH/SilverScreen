using Adw;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Player.Live;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Player.Comments;
using SilverScreen.Player.LiveChat;
using SilverScreen.Player.RichText;
using SilverScreen.Queue;
using Window = Gtk.Window;

namespace SilverScreen.Player;

internal interface IEmbeddedPlayerPresenter
{
    bool HasMedia { get; }
    bool HasActiveSession { get; }
    bool IsPaused { get; }
    bool IsEnded { get; }
    NowPlayingSnapshot NowPlaying { get; }
    Task<string> PresentAsync(PlaybackRequest request);
    event EventHandler? PlaybackStateChanged;
    Task TogglePauseAsync();
    Task NextAsync();
    Task StopAsync();
}

/// <summary>
///     Thin, declaratively composed embedded player view bound to <see cref="PlayerViewModel" />.
///     Owns its feature-scoped DI container, GTK layout/chrome, and Giral <see cref="ActionAttribute" />
///     playback shortcuts.
/// </summary>
[View(Composable = true, Lazy = true)]
public sealed partial class EmbeddedPlayerView(
    INavigationService navigation,
    PlayerDependencies dependencies,
    PlayerViewModel viewModel,
    QueueViewModel queueViewModel,
    LiveChatViewModel liveChatViewModel)
    : View<OverlaySplitView>, IFeatureScope, IEmbeddedPlayerPresenter
{
    private static readonly ILogger Logger = Log.ForContext<EmbeddedPlayerView>();
    private static readonly TimeSpan CommentsPrewarmDelay = TimeSpan.FromMilliseconds(450);
    private PlayerChromeController? _chrome;
    private Task<CommentsView?>? _commentsLoadTask;
    private ScopedDelay? _commentsPrewarmDelay;
    private Task<PlayerErrorView?>? _errorLoadTask;
    private Func<Window?>? _hostWindowProvider;
    private bool _playerQueueWired;
    private Task<PlayerStatsView?>? _statsLoadTask;
    private PlayerSubtitlePositionController? _subtitlePosition;

    private PlayerSurfaceView Surface => (PlayerSurfaceView)SurfaceHost.MountedView!;
    private PlayerHeaderBarView HeaderBar => (PlayerHeaderBarView)HeaderBarHost.MountedView!;
    private PlayerControlsBarView ControlsBar => (PlayerControlsBarView)ControlsBarHost.MountedView!;
    private PlayerTimelineView Timeline => ControlsBar.Timeline!;
    private PlayerStatsView? Stats => StatsHost.MountedView as PlayerStatsView;
    private PlayerInfoPanelView InfoPanel => (PlayerInfoPanelView)InfoPanelHost.MountedView!;
    private PlayerCommentsCueView CommentsCue => (PlayerCommentsCueView)CommentsCueHost.MountedView!;
    private LiveChatOverlayView LiveChatOverlay => (LiveChatOverlayView)LiveChatOverlayHost.MountedView!;

    public bool HasMedia => viewModel.HasMedia;

    public bool HasActiveSession => viewModel.HasMedia ||
                                    viewModel.CurrentVideo is not null ||
                                    viewModel.Loading.IsLoading ||
                                    viewModel.Error is not null;

    public bool IsPaused => viewModel.IsPaused;
    public bool IsEnded => viewModel.IsEnded;

    public NowPlayingSnapshot NowPlaying
    {
        get
        {
            var video = viewModel.CurrentVideo;
            var state = viewModel.PlaybackState;
            var duration = state.Duration > TimeSpan.Zero
                ? state.Duration
                : video?.Duration ?? TimeSpan.Zero;
            return new NowPlayingSnapshot(
                video,
                viewModel.HasMedia,
                viewModel.IsPaused,
                viewModel.IsEnded,
                viewModel.Loading.IsBuffering || viewModel.Loading.IsLoading,
                state.IsLive,
                state.Position,
                duration,
                viewModel.Queue.CanGoNext);
        }
    }

    public event EventHandler? PlaybackStateChanged;

    public Task<string> PresentAsync(PlaybackRequest request)
    {
        return viewModel.PresentAsync(request);
    }

    public Task TogglePauseAsync()
    {
        viewModel.TogglePause();
        return Task.CompletedTask;
    }

    public Task NextAsync()
    {
        viewModel.NextVideo();
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        viewModel.Stop();
        return Task.CompletedTask;
    }

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<HostWindowAccessor>();
        services.AddScoped<IMpvEngine>(static sp =>
        {
            var dispatcher = sp.GetRequiredService<IUiDispatcher>();
            return new MpvEngine(
                action => DispatchSafe(dispatcher, action),
                sp.GetService<IExternalSubtitlePreparer>());
        });
        services.AddScoped<PlaybackSourceLoader>(static sp =>
            new PlaybackSourceLoader(sp.GetRequiredService<IYouTubeMediaResolver>()));
        services.AddScoped<DesktopMediaIntegration>(static sp =>
        {
            var hostAccessor = sp.GetRequiredService<HostWindowAccessor>();
            var nav = sp.GetRequiredService<INavigationService>();
            return new DesktopMediaIntegration(
                () => nav.NavigateToPlayer(),
                () => hostAccessor.GetWindow(),
                sp.GetRequiredService<IUiDispatcher>());
        });
        services.AddScoped<PlayerViewModel>(static sp =>
        {
            var dispatcher = sp.GetRequiredService<IUiDispatcher>();
            return new PlayerViewModel(
                sp.GetRequiredService<IMpvEngine>(),
                sp.GetRequiredService<PlaybackSourceLoader>(),
                sp.GetRequiredService<PlayerDependencies>(),
                action => DispatchSafe(dispatcher, action),
                sp.GetRequiredService<DesktopMediaIntegration>());
        });
        services.AddScoped<PlayerLinkRouter>(static sp =>
        {
            var vm = sp.GetRequiredService<PlayerViewModel>();
            var nav = sp.GetRequiredService<INavigationService>();
            return new PlayerLinkRouter(
                vm.SeekAbsolute,
                video => vm.PresentAsync(new PlaybackRequest([video])).FireAndForget(Logger),
                (url, name) => nav.NavigateToChannel(url, name),
                tag => nav.NavigateToSearch("#" + tag),
                vm.OpenExternalLink,
                postId => nav.NavigateToPost(postId));
        });
        services.AddScoped<CommentsViewModel>(static sp =>
            new CommentsViewModel(
                sp.GetRequiredService<IYouTubeCommentService>(),
                sp.GetRequiredService<IPreferencesService>(),
                sp.GetService<INotificationService>()));
        services.AddScoped<QueueViewModel>(static sp =>
            new QueueViewModel(
                sp.GetRequiredService<IQueueService>(),
                new PlayerViewModelPlaybackService(sp.GetRequiredService<PlayerViewModel>())));
        services.AddScoped<LiveChatViewModel>(static sp =>
        {
            var dispatcher = sp.GetRequiredService<IUiDispatcher>();
            return new LiveChatViewModel(
                sp.GetService<ILiveChatService>(),
                action => DispatchSafe(dispatcher, action));
        });
    }

    protected override void OnInitialized()
    {
        var hostAccessor = Context.Services.GetRequiredService<HostWindowAccessor>();
        _hostWindowProvider = () => Root.GetRoot() as Window;
        hostAccessor.GetWindow = _hostWindowProvider;

        var surface = Surface;
        if (PlayerQueueSidebarHost.MountedView is QueueView existingQueue)
            WirePlayerQueueView(existingQueue);
        surface.DoubleClicked += OnSurfaceDoubleClicked;
        surface.SurfaceResized += OnSurfaceResized;

        // Mount the bottom-edge info cue separately from the full-screen InfoPanel backdrop
        var infoCueWidget = InfoPanel.CueWidget;
        PlayerOverlay.AddOverlay(infoCueWidget);
        Lifetime.OnRetire(() =>
        {
            if (infoCueWidget.GetParent() == PlayerOverlay)
                PlayerOverlay.RemoveOverlay(infoCueWidget);
        });

        _subtitlePosition = new PlayerSubtitlePositionController(
            Lifetime,
            PlayerOverlay,
            ControlsBarHost,
            viewModel.Engine.SetSubtitlePosition);

        _chrome = new PlayerChromeController(
            Lifetime,
            ViewAsync,
            Root,
            HeaderBarHost,
            CenterControlsHost,
            ControlsBarHost,
            () => ControlsBar.IsPopoverOpen || InfoPanel.IsOpen || HeaderBar.IsPopoverOpen || Timeline.IsScrubbing ||
                  LiveChatOverlay.IsComposerOpen,
            () => viewModel.IsPlaying && !Root.ShowSidebar && !PlayerQueueSplitView.ShowSidebar,
            (x, y) =>
            {
                var h = Root.GetAllocatedHeight();
                var w = Root.GetAllocatedWidth();
                InfoPanel.UpdatePointer(x, y, w, h, viewModel.HasMedia);
                if (!viewModel.IsOfflineMode)
                    CommentsCue.UpdatePointer(x, y, w, h, Root.ShowSidebar, viewModel.HasMedia);
                else
                    CommentsCue.ClearPointer();
            },
            visible =>
            {
                viewModel.SetChromeVisible(visible);
                _subtitlePosition.SetControlsVisible(visible);
                UpdateLiveChatOverlayInsets(visible);
            },
            () =>
            {
                InfoPanel.ClearPointer();
                CommentsCue.ClearPointer();
            });

        // Digit keys: 1-4 page through Stats when open; 1-9 seek to 10%-90% when playing
        var digitKeyController = EventControllerKey.New();
        digitKeyController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onDigitKey =
            OnDigitKeyPressed;
        digitKeyController.OnKeyPressed += onDigitKey;
        Root.AddController(digitKeyController);

        // Reactive bindings between PlayerViewModel and shell/sidebar widgets
        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.CurrentVideo, _ => SyncLiveChatSession());
        bindings.Observe(static vm => vm.Live, _ => SyncLiveChatSession());
        bindings.Observe(static vm => vm.ChatDisplayMode, _ => SyncLiveChatSession());
        bindings.Observe(static vm => vm.PlaybackState, state =>
        {
            if (liveChatViewModel.IsReplay)
                liveChatViewModel.UpdatePlaybackPosition(state.Position);
        });
        Action<double, bool> onLiveChatSeek = (seconds, _) =>
        {
            if (liveChatViewModel.IsReplay)
                liveChatViewModel.OnPlaybackSeek(TimeSpan.FromSeconds(seconds));
        };
        viewModel.SeekPerformed += onLiveChatSeek;
        Lifetime.OnRetire(() => viewModel.SeekPerformed -= onLiveChatSeek);
        bindings.Observe(static vm => vm.Error, error =>
        {
            var suppressed = error is not null;
            _chrome.SetPlaybackControlsSuppressed(suppressed);
            _subtitlePosition.SetControlsSuppressed(suppressed);
            if (suppressed)
                EnsureErrorViewLoadedAsync().FireAndForget(Logger);
        });
        bindings.Observe(static vm => vm.Queue, queue =>
        {
            queueViewModel.SetCurrentPlayingIndex(queue.CurrentIndex);
            if (PlayerQueueSidebarHost.MountedView is QueueView mountedQueue)
                mountedQueue.IsQueuePlaybackActive = queue.IsQueuePlayback;
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        });
        bindings.Observe(static vm => vm.IsCommentsOpen, open =>
        {
            if (open)
                EnsureCommentsLoadedAsync().FireAndForget(Logger);
            if (Root.ShowSidebar != open)
                Root.ShowSidebar = open;
        });
        bindings.Observe(static vm => vm.IsStatsOpen, open =>
        {
            if (open)
                EnsureStatsLoadedAsync().FireAndForget(Logger);
        });
        bindings.Observe(static vm => vm.IsQueueOpen, open =>
        {
            if (open)
                EnsurePlayerQueueLoadedAsync().FireAndForget(Logger);
            if (PlayerQueueSplitView.ShowSidebar != open)
                PlayerQueueSplitView.ShowSidebar = open;
        });

        // Pre-warm the comments sidebar after initial player presentation settles so opening
        // comments later is immediate without adding work to first-time player open.
        if (!viewModel.IsOfflineMode)
            _commentsPrewarmDelay = ViewAsync.Delay(CommentsPrewarmDelay, () =>
            {
                _commentsPrewarmDelay = null;
                if (!IsRetired && HasActiveSession && !viewModel.IsOfflineMode)
                    EnsureCommentsLoadedAsync().FireAndForget(Logger);
            });

        viewModel.PlaybackStateChanged += OnViewModelPlaybackStateChanged;
        viewModel.PresentRequested += OnPresentRequested;
        viewModel.ReturnToShellRequested += OnReturnToShellRequested;
        viewModel.ChromeActivityRequested += OnChromeActivityRequested;
        viewModel.OpenExternalLinkRequested += OpenExternalLink;
        viewModel.FocusSurfaceRequested += OnFocusSurfaceRequested;

        Lifetime.OnRetire(() =>
        {
            _commentsPrewarmDelay?.Cancel();
            _commentsPrewarmDelay = null;
            digitKeyController.OnKeyPressed -= onDigitKey;
            Root.RemoveController(digitKeyController);
            surface.DoubleClicked -= OnSurfaceDoubleClicked;
            surface.SurfaceResized -= OnSurfaceResized;
            viewModel.PlaybackStateChanged -= OnViewModelPlaybackStateChanged;
            viewModel.PresentRequested -= OnPresentRequested;
            viewModel.ReturnToShellRequested -= OnReturnToShellRequested;
            viewModel.ChromeActivityRequested -= OnChromeActivityRequested;
            viewModel.OpenExternalLinkRequested -= OpenExternalLink;
            viewModel.FocusSurfaceRequested -= OnFocusSurfaceRequested;
            hostAccessor.GetWindow = static () => null;
            PlaybackStateChanged = null;
        });
    }

    // --- Unified Player Commands ---

    [Action("view.toggle-pause",
        ShortcutId = SilverScreenCommands.TogglePause,
        Title = "Play / Pause",
        Category = "Playback",
        CategoryOrder = 20,
        Order = 1,
        Shortcut = "space|k",
        ActiveOnly = true,
        AllowBareKeys = true,
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteTogglePause()
    {
        viewModel.TogglePause();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSeekBackward()
    {
        viewModel.SeekRelative(-10);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSeekForward()
    {
        viewModel.SeekRelative(10);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteStepFrameBackward()
    {
        viewModel.StepFrame(false);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteStepFrameForward()
    {
        viewModel.StepFrame(true);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSeekToBeginning()
    {
        viewModel.SeekToBeginning();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleMute()
    {
        viewModel.ToggleMute();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteVolumeUp()
    {
        viewModel.AdjustVolume(5);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteVolumeDown()
    {
        viewModel.AdjustVolume(-5);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSpeedDecrease()
    {
        viewModel.AdjustSpeed(-0.25);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteSpeedIncrease()
    {
        viewModel.AdjustSpeed(0.25);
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteNextVideo()
    {
        viewModel.NextVideo();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecutePreviousVideo()
    {
        viewModel.PreviousVideo();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecutePreferredSubtitle()
    {
        viewModel.TogglePreferredSubtitle();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteResumeOrSkip()
    {
        viewModel.ExecuteResumeOrSkip();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleFullscreen()
    {
        ToggleFullscreen();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleVideoInfo()
    {
        viewModel.ToggleInfoPanel();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteToggleStats()
    {
        ToggleStatsAsync().FireAndForget(Logger);
    }

    private async Task ToggleStatsAsync()
    {
        var stats = await EnsureStatsLoadedAsync();
        if (IsRetired || stats is null)
            return;
        stats.CycleOrOpen();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteReturnToShell()
    {
        if (Stats is { IsOpen: true }) viewModel.SetStatsOpen(false);
        else if (Timeline.IsScrubbing) Timeline.CancelScrubbing();
        else if (viewModel.IsQueueOpen) viewModel.SetQueueOpen(false);
        else if (viewModel.IsCommentsOpen) viewModel.SetCommentsOpen(false);
        else if (viewModel.IsInfoPanelOpen) viewModel.SetInfoPanelOpen(false);
        else viewModel.ReturnToShell();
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
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteTogglePlayerQueue()
    {
        viewModel.ToggleQueue();
    }

    [Action("view.cycle-live-chat",
        Title = "Cycle live chat",
        Category = "Player",
        CategoryOrder = 40,
        Order = 25,
        Shortcut = "c",
        ActiveOnly = true,
        AllowBareKeys = true,
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
        PropagationPhase = PropagationPhase.Capture,
        ContextGroup = "player")]
    private void ExecuteCycleLiveChat()
    {
        viewModel.CycleChatDisplayMode();
    }

    private void UpdateLiveChatOverlayInsets(bool chromeVisible)
    {
        if (!Lifetime.IsActive) return;
        if (!chromeVisible)
        {
            LiveChatOverlay.SetChromeInsets(12, 12);
            return;
        }

        var headerH = HeaderBarHost.GetAllocatedHeight();
        var controlsH = ControlsBarHost.GetAllocatedHeight();
        LiveChatOverlay.SetChromeInsets(
            headerH > 0 ? headerH + 8 : 56,
            controlsH > 0 ? controlsH + 8 : 108);
    }

    private void SyncLiveChatSession()
    {
        var video = viewModel.CurrentVideo;
        var live = viewModel.Live;
        if (video is null || !live.SupportsChat || viewModel.ChatDisplayMode == LiveChatDisplayMode.Off)
        {
            liveChatViewModel.Disconnect();
            return;
        }

        var isReplay = live is { IsLive: false, IsUpcoming: false };
        var offlineArchive = TryFindOfflineChatArchive(video);
        if (viewModel.IsOfflineMode && offlineArchive is null)
        {
            liveChatViewModel.Disconnect();
            return;
        }

        liveChatViewModel.AttachVideo(
            video.Id,
            isReplay,
            offlineArchive,
            isReplay ? viewModel.PlaybackState.Position : null);

        if (viewModel.ChatDisplayMode == LiveChatDisplayMode.Overlay)
            UpdateLiveChatOverlayInsets(viewModel.IsChromeVisible);
    }

    private string? TryFindOfflineChatArchive(VideoSummary video)
    {
        var localPath = video.LocalFilePath;
        if (string.IsNullOrWhiteSpace(localPath) &&
            viewModel.CurrentLibraryEntry is { } entry &&
            dependencies.Library is { } library)
        {
            var track = entry.GetPreferredVideoTrack(library.LibraryDirectory);
            if (track is not null)
                localPath = Path.Combine(library.LibraryDirectory, track.RelativeFilePath);
        }

        if (string.IsNullOrWhiteSpace(localPath))
            return null;

        var candidate = Path.ChangeExtension(localPath, ".live_chat.ndjson");
        return File.Exists(candidate) ? candidate : null;
    }

    // --- View Callbacks ---

    private bool OnDigitKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsTextInputFocused())
            return false;

        if (Stats is { IsOpen: true } stats)
            return stats.HandleKeyPress(args.Keyval);

        if (!viewModel.HasMedia)
            return false;

        // Ignore modified shortcuts (Ctrl+1, Alt+1, etc.)
        if ((args.State & (ModifierType.ControlMask | ModifierType.AltMask | ModifierType.SuperMask)) != 0)
            return false;

        var digit = args.Keyval switch
        {
            >= 0x31 and <= 0x39 => (int)(args.Keyval - 0x30),
            >= 0xFFB1 and <= 0xFFB9 => (int)(args.Keyval - 0xFFB0),
            _ => 0
        };
        if (digit == 0) return false;

        viewModel.SeekToFraction(digit / 10.0);
        return true;
    }

    private bool IsTextInputFocused()
    {
        if (Root.GetRoot() is not Window window)
            return false;

        for (var current = window.GetFocus(); current is not null; current = current.GetParent())
        {
            if (current is Editable or TextView)
                return true;
            if (ReferenceEquals(current, window))
                break;
        }

        return false;
    }

    private void ToggleFullscreen()
    {
        if (_hostWindowProvider?.Invoke() is not { } w) return;
        var fs = !w.Fullscreened;
        if (fs) w.Fullscreen();
        else w.Unfullscreen();
        viewModel.SetFullscreen(fs);
    }

    private void OnSurfaceDoubleClicked(object? sender, EventArgs e)
    {
        ToggleFullscreen();
    }

    private void OnSurfaceResized(object? sender, EventArgs e)
    {
        _subtitlePosition?.OnLayoutChanged();
    }

    private void OnPresentRequested()
    {
        if (IsRetired) return;
        navigation.NavigateToPlayer();
        if (dependencies.Preferences.GetPreferences().OpenInFullscreen && _hostWindowProvider?.Invoke() is { } w)
        {
            w.Fullscreen();
            viewModel.SetFullscreen(true);
        }

        Root.GrabFocus();
        if (SurfaceHost.MountedView is PlayerSurfaceView { IsRendererReady: false } surface)
            surface.MakeCurrent();
    }

    private void OnReturnToShellRequested()
    {
        if (_hostWindowProvider?.Invoke() is { } w)
        {
            w.Unfullscreen();
            viewModel.SetFullscreen(false);
        }

        if (!navigation.GoBack())
            navigation.NavigateTo(dependencies.OfflineMode?.IsOfflineMode == true
                ? NavigationPage.Library
                : NavigationPage.Home);
    }

    private void OnChromeActivityRequested()
    {
        _chrome?.RegisterActivity();
    }

    private void OnFocusSurfaceRequested()
    {
        if (IsRetired || IsTextInputFocused()) return;
        if (viewModel.HasMedia && SurfaceHost.MountedView is PlayerSurfaceView surface)
            surface.GrabFocus();
        else
            Root.GrabFocus();
    }

    private void OnViewModelPlaybackStateChanged()
    {
        PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCommentsSidebarToggled()
    {
        if (Root.ShowSidebar)
            EnsureCommentsLoadedAsync().FireAndForget(Logger);
        viewModel.SetCommentsOpen(Root.ShowSidebar);
    }

    private Task<CommentsView?> EnsureCommentsLoadedAsync()
    {
        return EnsureLazyViewAsync(CommentsSidebarHost.MountedView, () => CommentsSidebarHost.LoadAsync(),
            ref _commentsLoadTask);
    }

    private Task<PlayerStatsView?> EnsureStatsLoadedAsync()
    {
        return EnsureLazyViewAsync(StatsHost.MountedView, () => StatsHost.LoadAsync(), ref _statsLoadTask);
    }

    private Task<PlayerErrorView?> EnsureErrorViewLoadedAsync()
    {
        return EnsureLazyViewAsync(ErrorHost.MountedView, () => ErrorHost.LoadAsync(), ref _errorLoadTask);
    }

    private Task<TView?> EnsureLazyViewAsync<TView>(object? mountedView, Func<ValueTask<TView>> loadAsync,
        ref Task<TView?>? cache)
        where TView : class
    {
        if (IsRetired) return Task.FromResult<TView?>(null);
        if (mountedView is TView mounted) return Task.FromResult<TView?>(mounted);
        return cache ??= RunAsync();

        async Task<TView?> RunAsync()
        {
            var loaded = await loadAsync();
            return IsRetired ? null : loaded;
        }
    }

    private void OnQueueSidebarToggled()
    {
        if (PlayerQueueSplitView.ShowSidebar)
            EnsurePlayerQueueLoadedAsync().FireAndForget(Logger);
        viewModel.SetQueueOpen(PlayerQueueSplitView.ShowSidebar);
    }

    private async Task EnsurePlayerQueueLoadedAsync()
    {
        if (IsRetired || _playerQueueWired)
            return;

        var queueView = PlayerQueueSidebarHost.MountedView as QueueView
                        ?? await PlayerQueueSidebarHost.LoadAsync();
        if (IsRetired || _playerQueueWired)
            return;

        WirePlayerQueueView(queueView);
    }

    private void WirePlayerQueueView(QueueView queueView)
    {
        if (_playerQueueWired)
            return;

        _playerQueueWired = true;
        queueView.IsQueuePlaybackActive = viewModel.Queue.IsQueuePlayback;
        queueView.TrackJumpRequested = viewModel.PlayQueueIndex;
        EventHandler onClose = (_, _) => viewModel.SetQueueOpen(false);
        queueView.CloseRequested += onClose;
        Lifetime.OnRetire(() => queueView.CloseRequested -= onClose);
    }

    private void OpenExternalLink(string url)
    {
        UiHelpers.OpenExternalUrlAsync(Root, url).FireAndForget(Logger);
    }

    private static void DispatchSafe(IUiDispatcher dispatcher, Action action)
    {
        dispatcher.TryDispatch(action);
    }

    private sealed class HostWindowAccessor
    {
        public Func<Window?> GetWindow { get; set; } = static () => null;
    }

    private sealed class PlayerViewModelPlaybackService(PlayerViewModel vm) : IPlaybackService
    {
        public Task<string> PlayAsync(PlaybackRequest request)
        {
            return vm.PresentAsync(request);
        }
    }
}