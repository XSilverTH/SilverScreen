using Adw;
using Giral;
using GObject;
using SilverScreen.Browsing.Search;
using SilverScreen.Queue;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Shell <see cref="Adw.HeaderBar" /> hosting navigation, search, account, queue, downloads, and refresh
///     controls.
/// </summary>
[View(Composable = true)]
public sealed partial class ShellHeaderBarView(
    ShellNavigator navigator,
    QueueViewModel queueViewModel,
    IShellRefreshCoordinator refreshCoordinator)
    : View<HeaderBar>
{
    public ViewSwitcher ViewSwitcher => HeaderViewSwitcher;

    protected override void OnInitialized()
    {
        ViewBindings.Bind(BackButton, b => b.Visible).From(navigator, n => n.ShowShellBackButton);
        ViewBindings.Bind(BackButton, b => b.TooltipText).From(navigator, n => n.BackTooltipText);

        ViewBindings.Bind(QueueButtonLabel, l => l.Label_)
            .From(queueViewModel, vm => vm.State.Items.Count.ToString());
        ViewBindings.Bind(QueueButton, b => b.Visible).From(queueViewModel, vm => vm.IsVisible);

        refreshCoordinator.LoadingChanged += OnRefreshLoadingChanged;
        Lifetime.OnRetire(() => refreshCoordinator.LoadingChanged -= OnRefreshLoadingChanged);
        UpdateRefreshState(refreshCoordinator.IsLoading);
    }

    public void BindQueueSplitView(OverlaySplitView splitView)
    {
        ArgumentNullException.ThrowIfNull(splitView);
        QueueButton.BindProperty("active", splitView, "show-sidebar",
            BindingFlags.Bidirectional | BindingFlags.SyncCreate);
    }

    /// <summary>Controls visibility of the title view switcher during responsive breakpoint shifts.</summary>
    public void SetTitleWidgetRevealed(bool revealed)
    {
        Root.TitleWidget = revealed ? HeaderViewSwitcher : null;
    }

    public void OpenSearch()
    {
        SearchButton.Popup();
    }

    private void OnRefreshLoadingChanged(object? sender, bool isLoading)
    {
        ViewAsync.Post(() => UpdateRefreshState(isLoading));
    }

    private void UpdateRefreshState(bool isLoading)
    {
        RefreshButton.Sensitive = !isLoading;
        HomeRefreshStack.VisibleChildName = isLoading ? "loading" : "idle";
    }

    private void OnSearchPopoverClosed()
    {
        if (SearchPopoverHost.MountedView is SearchPopoverView popover)
            popover.OnClosed();
    }

    private void OnSearchPopoverVisibleChanged()
    {
        if (!SearchPopover.GetVisible())
            return;

        if (SearchPopoverHost.MountedView is SearchPopoverView existing)
        {
            existing.OnOpened();
            return;
        }

        ViewAsync.Run(async ct =>
        {
            if (await SearchPopoverHost.LoadAsync(ct) is { } loaded)
                loaded.OnOpened();
        });
    }
}