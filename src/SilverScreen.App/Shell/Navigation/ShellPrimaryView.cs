using Giral;
using Giral.Adwaita;
using SilverScreen.Browsing.History;
using SilverScreen.Browsing.Home;
using SilverScreen.Browsing.Subscriptions;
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
    IShellRefreshCoordinator refreshCoordinator)
    : View<Adw.ViewStack>
{
    private DestinationSelector? _selector;

    public Adw.ViewStack ViewStack => Root;
    public DestinationSelector Selector => _selector
        ?? throw new InvalidOperationException("ShellPrimaryView has not been initialized.");

    protected override void OnInitialized()
    {
        var selector = Root.CreateSelector(Context);
        _selector = selector;

        selector.Register<HomeFeedView>(
            "home",
            "Home",
            new NavigationDestinationOptions(IconName: "go-home-symbolic"));
        selector.Register<SubscriptionsView>(
            "subscriptions",
            "Subscriptions",
            new NavigationDestinationOptions(IconName: "subscriptions-symbolic"));
        selector.Register<HistoryFeedView>(
            "history",
            "History",
            new NavigationDestinationOptions(IconName: "document-open-recent-symbolic"));
        selector.Register<LibraryView>(
            "library",
            "Library",
            new NavigationDestinationOptions(IconName: "folder-download-symbolic"));

        selector.SelectionChanged += OnSelectionChanged;
        Lifetime.OnRetire(() => selector.SelectionChanged -= OnSelectionChanged);

        navigator.NotifyPrimaryViewReady(this);

        ViewAsync.Run(async ct =>
        {
            await selector.SelectAsync("home", ct);
            refreshCoordinator.NotifyLoadingChanged();
        });
    }

    private void OnSelectionChanged(object? sender, EventArgs args) =>
        refreshCoordinator.NotifyLoadingChanged();
}
