using Adw;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Queue;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Queue toggle button and live item-count badge in the shell header bar.
/// </summary>
[View(Composable = true)]
public sealed partial class QueueHeaderButtonView(QueueViewModel viewModel)
    : View<ToggleButton, QueueViewModel>(viewModel)
{
    protected override void OnInitialized()
    {
        SetButtonVisible(false);
    }

    protected override void OnViewModelBound()
    {
        Bind(QueueButtonLabel, l => l.Label_)
            .From(vm => vm.State.Items.Count.ToString());
        Bindings.Observe(ViewModel, static vm => vm.IsVisible, SetButtonVisible);
        ViewAsync.Idle(() =>
        {
            if (!IsRetired)
                SetButtonVisible(ViewModel.IsVisible);
        });
    }

    public void BindToSplitView(OverlaySplitView splitView)
    {
        ArgumentNullException.ThrowIfNull(splitView);
        Root.BindProperty("active", splitView, "show-sidebar",
            BindingFlags.Bidirectional | BindingFlags.SyncCreate);
    }

    private void SetButtonVisible(bool visible)
    {
        Root.Visible = visible;
        if (Root.GetParent() is ViewHost host)
            host.Visible = visible;
    }
}