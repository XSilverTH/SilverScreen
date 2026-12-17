using Giral;
using Gtk;

namespace SilverScreen.Player.Info;

/// <summary>
///     Side hover cue button revealed near the player's start edge to open comments.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerCommentsCueView(PlayerViewModel viewModel) : View<Revealer>
{
    private bool _leftEdgeActive;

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
    }

    public void UpdatePointer(double x, double y, double width, double height, bool commentsOpen, bool hasMedia)
    {
        if (!hasMedia || commentsOpen || width <= 0 || height <= 0)
        {
            if (!_leftEdgeActive) return;
            _leftEdgeActive = false;
            Root.RevealChild = false;
            return;
        }

        var inZone = PlayerCueGeometry.IsCommentsCueActive(x, y, width, height, _leftEdgeActive);
        if (_leftEdgeActive == inZone) return;
        _leftEdgeActive = inZone;
        if (inZone) SyncHostVisibility(true);
        Root.RevealChild = inZone;
    }

    public void Hide()
    {
        _leftEdgeActive = false;
        Root.RevealChild = false;
        SyncHostVisibility(false);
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

    private void OnRevealerChildRevealed()
    {
        if (Root is { ChildRevealed: false, RevealChild: false })
            SyncHostVisibility(false);
    }
}
