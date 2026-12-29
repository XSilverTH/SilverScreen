using Adw;
using Giral;
using Giral.Adwaita;
using SilverScreen.Browsing.History;
using SilverScreen.Browsing.Home;
using SilverScreen.Browsing.Subscriptions;
using SilverScreen.Core.Common;
using SilverScreen.Downloads;

namespace SilverScreen.Shell.Navigation;

/// <summary>
///     Primary tabbed shell view hosting SilverScreen's four root destinations
///     (<c>Home</c>, <c>Subscriptions</c>, <c>History</c>, <c>Library</c>) via Giral's
///     <see cref="DestinationSelector" /> over <see cref="Adw.ViewStack" />.
/// </summary>
[View]
public sealed partial class ShellPrimaryView(
    ShellNavigator navigator,
    IShellRefreshCoordinator refreshCoordinator,
    IOfflineModeService offlineMode)
    : View<ViewStack>
{
    private static readonly string[] OnlineTabIds = ["home", "subscriptions", "history"];
    private DestinationSelector? _selector;

    public ViewStack ViewStack => Root;

    public DestinationSelector Selector => _selector
                                           ?? throw new InvalidOperationException(
                                               "ShellPrimaryView has not been initialized.");

    protected override void OnInitialized()
    {
        var selector = Root.CreateSelector(Context);
        _selector = selector;

        selector.Register<HomeFeedView>(
            "home",
            "Home",
            new NavigationDestinationOptions("go-home-symbolic"));
        selector.Register<SubscriptionsView>(
            "subscriptions",
            "Subscriptions",
            new NavigationDestinationOptions("subscriptions-symbolic"));
        selector.Register<HistoryFeedView>(
            "history",
            "History",
            new NavigationDestinationOptions("document-open-recent-symbolic"));
        selector.Register<LibraryView>(
            "library",
            "Library",
            new NavigationDestinationOptions("folder-download-symbolic"));

        selector.SelectionChanged += OnSelectionChanged;
        offlineMode.OfflineModeChanged += OnOfflineModeChanged;
        Lifetime.OnRetire(() =>
        {
            selector.SelectionChanged -= OnSelectionChanged;
            offlineMode.OfflineModeChanged -= OnOfflineModeChanged;
        });

        navigator.NotifyPrimaryViewReady(this);

        ViewAsync.Run(async ct =>
        {
            await offlineMode.InitializeAsync(ct);
            if (IsRetired) return;

            ApplyOfflineTabVisibility(offlineMode.IsOfflineMode);
            var initialTab = offlineMode.IsOfflineMode ? "library" : "home";
            await selector.SelectAsync(initialTab, ct);
            refreshCoordinator.NotifyLoadingChanged();
        });
    }

    private void OnOfflineModeChanged(object? sender, OfflineModeChangedEventArgs args)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired) return;
            ApplyOfflineTabVisibility(args.IsOfflineMode);
            if (args.IsOfflineMode && _selector is not null)
                ViewAsync.Run(async ct => await _selector.SelectAsync("library", ct));
        });
    }

    private void ApplyOfflineTabVisibility(bool isOffline)
    {
        foreach (var tabId in OnlineTabIds)
        {
            if (Root.GetChildByName(tabId) is { } child && Root.GetPage(child) is { } page)
                page.SetVisible(!isOffline);
        }
    }

    private void OnSelectionChanged(object? sender, EventArgs args)
    {
        refreshCoordinator.NotifyLoadingChanged();
    }
}