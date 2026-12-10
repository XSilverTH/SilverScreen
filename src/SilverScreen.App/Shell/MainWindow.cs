using Adw;
using Giral;
using Giral.Adwaita;
using GLib;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Infrastructure.Downloads;
using SilverScreen.Queue;
using ApplicationWindow = Adw.ApplicationWindow;
using Object = GObject.Object;
using PreferencesDialog = SilverScreen.Preferences.PreferencesDialog;

namespace SilverScreen.Shell;

[View]
public sealed partial class MainWindow(
    AccountServices account,
    ShellNavigator navigator,
    NotificationService notifications,
    IShellRefreshCoordinator refreshCoordinator,
    IWindowStateStore windowStateStore,
    WindowEmbeddedPlayerPresenter playerPresenter,
    InitialQueryState initialQueryState,
    IDownloadService? downloads = null)
    : Window<ApplicationWindow>
{
    private static readonly ILogger Logger = Log.ForContext<MainWindow>();
    private EmbeddedPlayerView? _embeddedPlayer;
    private NavigationController? _navigationController;
    private ShellPrimaryView? _primaryView;
    private bool _queueSidebarOpen;
    private Toasts? _toasts;

    protected override void OnInitialized()
    {
        Logger.Debug("Initializing MainWindow (Giral)");

        // 1. Desktop services: Toasts & Window State (without persisting transient fullscreen)
        _toasts = ToastOverlay.CreateToasts(Context);
        notifications.Attach(ToastOverlay, _toasts, Context.Dispatcher);
        Lifetime.OnRetire(() => notifications.Detach(_toasts));

        TrackWindowState(windowStateStore, "main", WindowStateOptions.WithoutFullscreen);

        // 2. Composed Queue sidebar & HeaderBar wiring
        if (QueueViewHost.MountedView is QueueView queueView)
        {
            queueView.CloseRequested += OnQueueCloseRequested;
            queueView.PlayFailed += OnQueuePlayFailed;
            Lifetime.OnRetire(() =>
            {
                queueView.CloseRequested -= OnQueueCloseRequested;
                queueView.PlayFailed -= OnQueuePlayFailed;
            });
        }

        if (HeaderBarHost.MountedView is ShellHeaderBarView headerBar)
        {
            headerBar.QueueButton?.BindToSplitView(QueueSplitView);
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
            if (Actions.TryGetAction("toggle-queue", out var action) && action is not null)
            {
                using var state = Variant.NewBoolean(_queueSidebarOpen);
                action.SetState(state);
            }
        };
        Object.NotifySignal.Connect(QueueSplitView, onSplitNotify, detail: "show-sidebar");
        Lifetime.OnRetire(() => Object.NotifySignal.Disconnect(QueueSplitView, onSplitNotify));

        // 3. Navigation: Adw.NavigationView (NavigationController) + ShellPrimaryView (DestinationSelector)
        _navigationController = ShellNavigationView.CreateNavigation(Context, new NavigationOptions(16));
        playerPresenter.Bind(EnsureEmbeddedPlayerAsync, Context.Dispatcher);
        Lifetime.OnRetire(() => playerPresenter.Detach());

        ViewAsync.Run(async ct =>
        {
            navigator.WhenPrimaryViewReady(primary =>
            {
                _primaryView = primary;
                if (HeaderBarHost.MountedView is ShellHeaderBarView header)
                    header.ViewSwitcher.Stack = primary.ViewStack;
                ViewSwitcherBar.Stack = primary.ViewStack;

                navigator.AttachHosts(
                    _navigationController,
                    primary.Selector,
                    SetPlayerVisibleAsync,
                    Context.Dispatcher);
                Lifetime.OnRetire(() => navigator.DetachHosts());
            });

            await _navigationController.PushAsync<ShellPrimaryView>("Home", NavigationCachePolicy.Retain, ct);

            initialQueryState.AttachHandler(OnExternalQuerySubmitted);
            Lifetime.OnRetire(() => initialQueryState.DetachHandler(OnExternalQuerySubmitted));
        });

        // 4. Download notifications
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
        Root.PresentShortcutsDialog(Context, new AdwaitaShortcutsOptions
        {
            IncludeUnassigned = false,
            OnlyActive = false
        });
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
        Shortcut = "<Alt>Left")]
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
        Shortcut = "<Control>r|F5")]
    private void RefreshActivePage()
    {
        refreshCoordinator.RefreshActivePageAsync().FireAndForget(Logger);
    }

    [Action("win.focus-search",
        ShortcutId = SilverScreenCommands.FocusSearch,
        Title = "Search YouTube",
        Category = "Navigation",
        CategoryOrder = 10,
        Order = 3,
        Shortcut = "<Control>l|<Control>f")]
    private void FocusSearch()
    {
        if (navigator.IsInPlayer)
            return;
        if (HeaderBarHost.MountedView is ShellHeaderBarView header)
            header.OpenSearch();
    }

    private async Task<EmbeddedPlayerView?> EnsureEmbeddedPlayerAsync()
    {
        if (IsRetired)
            return null;

        if (_embeddedPlayer is not null)
            return _embeddedPlayer;

        var mounted = await EmbeddedPlayerHost.LoadAsync();
        if (mounted is EmbeddedPlayerView player)
        {
            _embeddedPlayer = player;
            playerPresenter.Attach(player);
            return player;
        }

        return null;
    }

    private async Task SetPlayerVisibleAsync(bool visible)
    {
        if (IsRetired)
            return;

        if (visible)
        {
            ViewShortcuts.Remove("shell-escape-back");
            var player = await EnsureEmbeddedPlayerAsync();
            MainStack.VisibleChildName = "player";
            player?.Activate();
            if (account.Preferences.GetPreferences().OpenInFullscreen)
                Root.Fullscreen();
        }
        else
        {
            _embeddedPlayer?.Deactivate();
            MainStack.VisibleChildName = "shell";
            Root.Unfullscreen();
            EnableShellEscapeShortcut();
        }
    }

    private void OnExternalQuerySubmitted(string query)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired)
                return;
            navigator.NavigateToSearch(query);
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
}