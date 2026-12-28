using Giral;
using Gtk;

namespace SilverScreen.Player.Info;

/// <summary>
///     Side hover cue button revealed near the player's start edge to open comments.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerCommentsCueView(PlayerViewModel viewModel) : View<Button>
{
    private EdgeHoverCueController? _cue;

    protected override void OnInitialized()
    {
        _cue = new EdgeHoverCueController(
            Root,
            ViewAsync,
            () => IsRetired,
            PlayerCueGeometry.IsCommentsCueActive,
            SyncHostVisibility);
        SyncHostVisibility(false);

        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.IsCommentsOpen, open =>
        {
            if (open) _cue.HideImmediate();
        });
        bindings.Observe(static vm => vm.CurrentVideo, video =>
        {
            if (video is null) _cue.HideImmediate();
        });

        Lifetime.OnRetire(() => _cue.CancelPending());
    }

    public void UpdatePointer(double x, double y, double width, double height, bool commentsOpen, bool hasMedia)
    {
        _cue?.UpdatePointer(x, y, width, height, hasMedia && !commentsOpen);
    }

    public void ClearPointer()
    {
        _cue?.ClearPointer();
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