using Giral;
using Gtk;

namespace SilverScreen.Player.Info;

/// <summary>
///     Encapsulates the side hover cue button revealed near the player's start edge to open comments.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerCommentsCueView : View<Revealer>
{
    private bool _leftEdgeActive;

    public event EventHandler? CueClicked;

    protected override void OnInitialized()
    {
        SyncHostVisibility(false);
        Lifetime.OnRetire(() => CueClicked = null);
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
        if (Root.GetParent() is ViewHost host)
        {
            host.SetVisible(visible);
            host.CanTarget = visible;
        }
    }

    private void OnCueButtonClicked()
    {
        CueClicked?.Invoke(this, EventArgs.Empty);
    }

    private void OnRevealerChildRevealed()
    {
        if (Root is { ChildRevealed: false, RevealChild: false })
            SyncHostVisibility(false);
    }
}