using Adw;
using Giral;
using Giral.Adwaita;
using GLib;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Downloads;
using SilverScreen.Preferences;
using SilverScreen.Queue;
using ApplicationWindow = Adw.ApplicationWindow;
using Object = GObject.Object;
using PreferencesDialog = SilverScreen.Preferences.PreferencesDialog;
using TimeSpan = System.TimeSpan;

namespace SilverScreen.Shell;

[View]
public sealed partial class MainWindow(
    IPreferencesService preferences,
    ShellNavigator navigator,
    NotificationService notifications,
    IShellRefreshCoordinator refreshCoordinator,
    IWindowStateStore windowStateStore,
    WindowEmbeddedPlayerPresenter playerPresenter,
    InitialQueryState initialQueryState,
    IOfflineModeService offlineMode,
    IDownloadService? downloads = null)
    : Window<ApplicationWindow>
{
    private static readonly ILogger Logger = Log.ForContext<MainWindow>();
    private static readonly TimeSpan IdlePlayerUnloadDelay = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _playerLifecycleGate = new(1, 1);
    private EmbeddedPlayerView? _embeddedPlayer;
    private ScopedDelay? _idlePlayerUnloadDelay;
    private NavigationController? _navigationController;
    private bool _playerSessionWasActive;
    private bool _queueSidebarOpen;
    private bool _shellQueueWired;
    private Toasts? _toasts;

    protected override void OnInitialized()
    {
        Logger.Debug("Initializing MainWindow (Giral)");

        // 1. Desktop services: Toasts & Window State (without persisting transient fullscreen)
        _toasts = ToastOverlay.CreateToasts(Context);
        notifications.Attach(ToastOverlay, _toasts, Context.Dispatcher);
        Lifetime.OnRetire(() => notifications.Detach(_toasts));

        TrackWindowState(windowStateStore, "main", WindowStateOptions.WithoutFullscreen);

        // 2. Composed Queue sidebar (lazily mounted on first open) & HeaderBar wiring
        if (QueueViewHost.MountedView is QueueView queueView)
            WireShellQueueView(queueView);

        if (HeaderBarHost.MountedView is ShellHeaderBarView headerBar)
        {
            headerBar.BindQueueSplitView(QueueSplitView);
            SignalHandler<Breakpoint> onApply = (_, _) => headerBar.SetTitleWidgetRevealed(false);
            SignalHandler<Breakpoint> onUnapply = (_, _) => headerBar.SetTitleWidgetRevealed(true);
            Breakpoint.OnApply += onApply;
            Breakpoint.OnUnapply += onUnapply;
            Lifetime.OnRetire(() =>
            {
                Breakpoint.OnApply -= onApply;
                Breakpoint.OnUnapply -= onUnapply;
            });
        }

        // Keep QueueSplitView.ShowSidebar synced with our stateful win.toggle-queue action
        SignalHandler<Object, Object.NotifySignalArgs> onSplitNotify = (_, _) =>
        {
            _queueSidebarOpen = QueueSplitView.ShowSidebar;
            if (_queueSidebarOpen)
                EnsureShellQueueViewLoadedAsync().FireAndForget(Logger);
            if (!Actions.TryGetAction("toggle-queue", out var action) || action is null) return;
            using var state = Variant.NewBoolean(_queueSidebarOpen);
            action.SetState(state);
        };
        Object.NotifySignal.Connect(QueueSplitView, onSplitNotify, detail: "show-sidebar");
        Lifetime.OnRetire(() => Object.NotifySignal.Disconnect(QueueSplitView, onSplitNotify));

        // 3. Navigation: Adw.NavigationView (NavigationController) + ShellPrimaryView (DestinationSelector)
        _navigationController = ShellNavigationView.CreateNavigation(
            Context,
            new NavigationOptions { DestinationCacheLimit = 2 });
        playerPresenter.Bind(EnsureEmbeddedPlayerAsync, Context.Dispatcher);
        playerPresenter.PlaybackStateChanged += OnPlayerPlaybackStateChanged;
        Lifetime.OnRetire(() =>
        {
            CancelIdlePlayerUnload();
            playerPresenter.PlaybackStateChanged -= OnPlayerPlaybackStateChanged;
            playerPresenter.Detach();
        });

        ViewAsync.Run(async ct =>
        {
            navigator.WhenPrimaryViewReady(primary =>
            {
                if (HeaderBarHost.MountedView is ShellHeaderBarView header)
                    header.ViewSwitcher.Stack = primary.ViewStack;
                ViewSwitcherBar.Stack = primary.ViewStack;

                navigator.AttachHosts(
                    _navigationController,
                    primary.Selector,
                    SetPlayerVisibleAsync,
                    Context.Dispatcher);
                Lifetime.OnRetire(navigator.DetachHosts);
            });

            await _navigationController.PushAsync<ShellPrimaryView>("Home", NavigationCachePolicy.Retain, ct);

            initialQueryState.AttachHandler(OnExternalQuerySubmitted);
            Lifetime.OnRetire(() => initialQueryState.DetachHandler(OnExternalQuerySubmitted));
        });

        // 4. Download notifications & Offline Mode wiring
        if (downloads is DownloadCoordinatorService coordinator)
        {
            coordinator.JobCompleted += OnDownloadJobCompleted;
            coordinator.JobFailed += OnDownloadJobFailed;
            Lifetime.OnRetire(() =>
            {
                coordinator.JobCompleted -= OnDownloadJobCompleted;
                coordinator.JobFailed -= OnDownloadJobFailed;
            });
        }

        offlineMode.OfflineModeChanged += OnOfflineModeChanged;
        offlineMode.ConnectivityRestored += OnConnectivityRestored;
        Lifetime.OnRetire(() =>
        {
            offlineMode.OfflineModeChanged -= OnOfflineModeChanged;
            offlineMode.ConnectivityRestored -= OnConnectivityRestored;
        });
        ApplyOfflineShellState(offlineMode.IsOfflineMode);

        // 5. Mouse button 8 (desktop back button)
        var mouse = GestureClick.New();
        mouse.SetButton(0);
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onMousePressed = (sender, _) =>
        {
            if (sender.GetCurrentButton() != 8 || !navigator.CanGoBack)
                return;
            navigator.GoBack();
            sender.SetState(EventSequenceState.Claimed);
        };
        mouse.OnPressed += onMousePressed;
        Root.AddController(mouse);
        Lifetime.OnRetire(() =>
        {
            mouse.OnPressed -= onMousePressed;
            Root.RemoveController(mouse);
        });

        // 6. Shell Escape -> GoBack (active only while in shell; Player owns its own ActiveOnly Escape command)
        EnableShellEscapeShortcut();
    }

    private void EnableShellEscapeShortcut()
    {
        ViewShortcuts.Set(
            "shell-escape-back",
            "Escape",
            "win.go-back",
            new ShortcutOptions(ShortcutScope.Local, true, ShortcutEditingPolicy.IgnoreWhenEditing),
            new CommandMetadata
            {
                Id = "shell.escape-back",
                VisibleInOverview = false,
                Remappable = false,
                ContextGroup = "shell",
                AllowBareKeys = true,
                EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing,
                SyncMenuAccelerator = false
            });
    }

    protected override void BindActions()
    {
        Actions.AddToggle(
            "toggle-queue",
            false,
            active =>
            {
                _queueSidebarOpen = active;
                QueueSplitView.ShowSidebar = active;
            },
            shortcut: "<Control><Shift>q",
            metadata: new CommandMetadata
            {
                Id = SilverScreenCommands.ToggleShellQueue,
                Title = "Toggle Queue Sidebar",
                Category = "Queue and playlists",
                CategoryOrder = 60,
                Order = 1
            });
    }

    // --- Unified Window Commands (single source of truth for menus, buttons, and Adw.ShortcutsDialog) ---

    [Action("win.preferences",
        ShortcutId = SilverScreenCommands.Preferences,
        Title = "Preferences",
        Category = "General",
        CategoryOrder = 0,
        Order = 10,
        Shortcut = "<Control>comma")]
    private void OpenPreferences()
    {
        Root.PresentDialog<PreferencesDialog>(Context);
    }

    [Action("win.shortcuts",
        ShortcutId = SilverScreenCommands.Shortcuts,
        Title = "Keyboard Shortcuts",
        Category = "General",
        CategoryOrder = 0,
        Order = 20,
        Shortcut = "<Control>question")]
    private void OpenShortcutsDialog()
    {
        Root.PresentDialog<PreferencesDialog>(Context,
            dialog => dialog.SelectPage(PreferencesPageId.Shortcuts));
    }

    [Action("win.about",
        ShortcutId = SilverScreenCommands.About,
        Title = "About SilverScreen",
        Category = "General",
        CategoryOrder = 0,
        Order = 30,
        VisibleInOverview = false)]
    private void OpenAbout()
    {
        ApplicationMetadata.PresentAboutDialog(Root);
    }

    [Action("win.go-back",
        ShortcutId = SilverScreenCommands.GoBack,
        Title = "Go Back",
        Category = "Navigation",
        CategoryOrder = 10,
        Order = 1,
        Shortcut = "<Alt>Left",
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing)]
    private void GoBack()
    {
        if (navigator.IsInPlayer || !navigator.CanGoBack)
            return;
        navigator.GoBack();
    }

    [Action("win.refresh",
        ShortcutId = SilverScreenCommands.Refresh,
        Title = "Refresh Active Page",
        Category = "Navigation",
        CategoryOrder = 10,
        Order = 2,
        Shortcut = "<Control>r|F5",
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing)]
    private void RefreshActivePage()
    {
        if (offlineMode.IsOfflineMode)
            return;
        refreshCoordinator.RefreshActivePageAsync().FireAndForget(Logger);
    }

    [Action("win.focus-search",
        ShortcutId = SilverScreenCommands.FocusSearch,
        Title = "Search YouTube",
        Category = "Navigation",
        CategoryOrder = 10,
        Order = 3,
        Shortcut = "<Control>l|<Control>f",
        EditingPolicy = ShortcutEditingPolicy.IgnoreWhenEditing)]
    private void FocusSearch()
    {
        if (navigator.IsInPlayer || offlineMode.IsOfflineMode)
            return;
        if (HeaderBarHost.MountedView is ShellHeaderBarView header)
            header.OpenSearch();
    }

    private async Task EnsureShellQueueViewLoadedAsync()
    {
        if (IsRetired || _shellQueueWired)
            return;

        var queueView = QueueViewHost.MountedView as QueueView ?? await QueueViewHost.LoadAsync();
        if (IsRetired || _shellQueueWired)
            return;

        WireShellQueueView(queueView);
    }

    private void WireShellQueueView(QueueView queueView)
    {
        if (_shellQueueWired)
            return;

        _shellQueueWired = true;
        queueView.CloseRequested += OnQueueCloseRequested;
        queueView.PlayFailed += OnQueuePlayFailed;
        Lifetime.OnRetire(() =>
        {
            queueView.CloseRequested -= OnQueueCloseRequested;
            queueView.PlayFailed -= OnQueuePlayFailed;
        });
    }

    private async Task<EmbeddedPlayerView?> EnsureEmbeddedPlayerAsync()
    {
        if (IsRetired)
            return null;

        CancelIdlePlayerUnload();
        await _playerLifecycleGate.WaitAsync();
        try
        {
            if (IsRetired)
                return null;

            if (_embeddedPlayer is { IsRetired: false })
                return _embeddedPlayer;

            if (_embeddedPlayer is not null)
            {
                _embeddedPlayer = null;
                playerPresenter.DetachView();
            }

            var mounted = await EmbeddedPlayerHost.LoadAsync();
            _embeddedPlayer = mounted;
            playerPresenter.Attach(mounted);
            return mounted;
        }
        finally
        {
            _playerLifecycleGate.Release();
        }
    }

    private void CancelIdlePlayerUnload()
    {
        _idlePlayerUnloadDelay?.Cancel();
        _idlePlayerUnloadDelay = null;
    }

    private void ScheduleIdlePlayerUnload()
    {
        if (IsRetired || !_playerSessionWasActive || navigator.IsInPlayer ||
            _embeddedPlayer is null or { HasActiveSession: true })
            return;

        CancelIdlePlayerUnload();
        _idlePlayerUnloadDelay = ViewAsync.Delay(IdlePlayerUnloadDelay, () =>
        {
            _idlePlayerUnloadDelay = null;
            UnloadIdleEmbeddedPlayerAsync().FireAndForget(Logger);
        });
    }

    private async Task UnloadIdleEmbeddedPlayerAsync()
    {
        if (IsRetired || !_playerSessionWasActive || navigator.IsInPlayer ||
            _embeddedPlayer is null or { HasActiveSession: true })
            return;

        await _playerLifecycleGate.WaitAsync();
        try
        {
            if (IsRetired || !_playerSessionWasActive || navigator.IsInPlayer ||
                _embeddedPlayer is null or { HasActiveSession: true })
                return;

            _embeddedPlayer = null;
            _playerSessionWasActive = false;
            playerPresenter.DetachView();
            await EmbeddedPlayerHost.ClearAsync();
            NativeMemoryTrimmer.RequestTrim(true, true);
        }
        finally
        {
            _playerLifecycleGate.Release();
        }
    }

    private void OnPlayerPlaybackStateChanged(object? sender, EventArgs e)
    {
        if (IsRetired || _embeddedPlayer is null)
            return;

        if (_embeddedPlayer.HasActiveSession)
        {
            CancelIdlePlayerUnload();
            _playerSessionWasActive = true;
            return;
        }

        if (!_playerSessionWasActive || navigator.IsInPlayer)
            return;

        ScheduleIdlePlayerUnload();
    }

    private async Task SetPlayerVisibleAsync(bool visible)
    {
        if (IsRetired)
            return;

        if (visible)
        {
            CancelIdlePlayerUnload();
            _playerSessionWasActive = true;
            ViewShortcuts.Remove("shell-escape-back");
            var player = await EnsureEmbeddedPlayerAsync();
            MainStack.VisibleChildName = "player";
            player?.Activate();
            if (preferences.GetPreferences().OpenInFullscreen)
                Root.Fullscreen();
        }
        else
        {
            if (_embeddedPlayer is not null)
                await _embeddedPlayer.DeactivateAsync();
            MainStack.VisibleChildName = "shell";
            Root.Unfullscreen();
            EnableShellEscapeShortcut();
            if (_embeddedPlayer is { HasActiveSession: false })
                ScheduleIdlePlayerUnload();
        }
    }

    private void OnExternalQuerySubmitted(string query)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired)
                return;

            if (offlineMode.IsOfflineMode)
            {
                notifications.ShowToast("Offline mode is active. Go online to open YouTube links or searches.");
                Root.Present();
                return;
            }

            var trimmed = query.Trim();
            var parsed = YouTubeUrlParser.Parse(trimmed);
            switch (parsed)
            {
                case YouTubeUrlParseResult.Post(var postId):
                    navigator.NavigateToPost(postId);
                    break;
                case YouTubeUrlParseResult.Channel(var channelPath):
                    navigator.NavigateToChannel($"https://www.youtube.com/{channelPath.Trim('/')}");
                    break;
                default:
                    navigator.NavigateToSearch(trimmed);
                    break;
            }

            Root.Present();
        });
    }

    private void OnQueueCloseRequested(object? sender, EventArgs e)
    {
        QueueSplitView.ShowSidebar = false;
    }

    private void OnQueuePlayFailed(object? sender, string error)
    {
        notifications.ShowToast(error);
    }

    private void OnDownloadJobCompleted(object? sender, DownloadJobEventArgs e)
    {
        var dest = e.Job.Options.DestinationKind == DownloadDestinationKind.Library
            ? "Library"
            : e.Job.TargetDirectory;
        notifications.ShowToast($"Downloaded “{e.Job.Video.Title}” to {dest}");
    }

    private void OnDownloadJobFailed(object? sender, DownloadJobEventArgs e)
    {
        notifications.ShowToast($"Download failed for “{e.Job.Video.Title}”");
    }

    private void OnOfflineModeChanged(object? sender, OfflineModeChangedEventArgs e)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired) return;
            ApplyOfflineShellState(e.IsOfflineMode);
            if (!e.IsOfflineMode) return;
            if (navigator.CurrentPage is not (NavigationPage.Library or NavigationPage.Player))
                navigator.NavigateTo(NavigationPage.Library);
            if (downloads is DownloadCoordinatorService coordinator)
                coordinator.PauseAllActiveAsync().FireAndForget(Logger);
        });
    }

    private void OnConnectivityRestored(object? sender, EventArgs e)
    {
        notifications.ShowActionToast(
            "Back online",
            "Go Online",
            () => offlineMode.SetOfflineMode(false));
    }

    private void ApplyOfflineShellState(bool isOffline)
    {
        ViewSwitcherBar.Visible = !isOffline;
    }
}