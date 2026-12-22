using Giral;
using Gtk;

namespace SilverScreen.Player.Info;

/// <summary>
///     Side hover cue button revealed near the player's start edge to open comments.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerCommentsCueView(PlayerViewModel viewModel) : View<Button>
{
    private static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(200);

    private ScopedDelay? _hideDelay;
    private bool _leftEdgeActive;
    private uint _revealTickId;

    protected override void OnInitialized()
    {
        SyncHostVisibility(false);

        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.IsCommentsOpen, open =>
        {
            if (open) Hide();
        });
        bindings.Observe(static vm => vm.CurrentVideo, video =>
        {
            if (video is null) Hide();
        });

        Lifetime.OnRetire(CancelPendingTransition);
    }

    public void UpdatePointer(double x, double y, double width, double height, bool commentsOpen, bool hasMedia)
    {
        if (!hasMedia || commentsOpen || width <= 0 || height <= 0)
        {
            if (!_leftEdgeActive) return;
            _leftEdgeActive = false;
            StartHideTransition();
            return;
        }

        var inZone = PlayerCueGeometry.IsCommentsCueActive(x, y, width, height, _leftEdgeActive);
        if (_leftEdgeActive == inZone) return;
        _leftEdgeActive = inZone;
        if (inZone)
            StartShowTransition();
        else
            StartHideTransition();
    }

    public void ClearPointer()
    {
        if (!_leftEdgeActive) return;
        _leftEdgeActive = false;
        StartHideTransition();
    }

    public void Hide()
    {
        CancelPendingTransition();
        _leftEdgeActive = false;
        Root.RemoveCssClass("revealed");
        SyncHostVisibility(false);
    }

    private void StartShowTransition()
    {
        CancelPendingTransition();
        var wasVisible = Root.GetVisible();
        SyncHostVisibility(true);

        if (wasVisible)
        {
            Root.AddCssClass("revealed");
            return;
        }

        // Wait one painted frame at the hidden transform before toggling .revealed so GTK starts the transition.
        var waitedInitialFrame = false;
        _revealTickId = Root.AddTickCallback((widget, _) =>
        {
            if (!waitedInitialFrame)
            {
                waitedInitialFrame = true;
                return true;
            }

            _revealTickId = 0;
            if (!IsRetired && _leftEdgeActive)
                widget.AddCssClass("revealed");
            return false;
        });
    }

    private void StartHideTransition()
    {
        CancelPendingTransition();
        var wasRevealed = Root.HasCssClass("revealed");
        Root.RemoveCssClass("revealed");

        if (!Root.GetVisible() || !wasRevealed)
        {
            SyncHostVisibility(false);
            return;
        }

        _hideDelay = ViewAsync.Delay(SlideDuration, () =>
        {
            _hideDelay = null;
            if (!IsRetired && !_leftEdgeActive)
                SyncHostVisibility(false);
        });
    }

    private void CancelPendingTransition()
    {
        _hideDelay?.Cancel();
        _hideDelay = null;

        if (_revealTickId == 0) return;
        Root.RemoveTickCallback(_revealTickId);
        _revealTickId = 0;
    }

    private void SyncHostVisibility(bool visible)
    {
        Root.SetVisible(visible);
        if (Root.GetParent() is not ViewHost host) return;
        host.SetVisible(visible);
        host.CanTarget = visible;
    }

    private void OnCueButtonClicked()
    {
        viewModel.SetCommentsOpen(true);
    }
}
