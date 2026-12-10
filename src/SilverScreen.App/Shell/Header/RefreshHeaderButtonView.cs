using Giral;
using Gtk;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Shell refresh button bound to the unified <c>win.refresh</c> action with a loading spinner.
/// </summary>
[View(Composable = true)]
public sealed partial class RefreshHeaderButtonView(IShellRefreshCoordinator refreshCoordinator)
    : View<Button>
{
    protected override void OnInitialized()
    {
        refreshCoordinator.LoadingChanged += OnLoadingChanged;
        Lifetime.OnRetire(() => refreshCoordinator.LoadingChanged -= OnLoadingChanged);
        UpdateState(refreshCoordinator.IsLoading);
    }

    private void OnLoadingChanged(object? sender, bool isLoading)
    {
        ViewAsync.Post(() => UpdateState(isLoading));
    }

    private void UpdateState(bool isLoading)
    {
        Root.Sensitive = !isLoading;
        HomeRefreshStack.VisibleChildName = isLoading ? "loading" : "idle";
        HomeRefreshSpinner.Spinning = isLoading;
    }
}