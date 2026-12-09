using Giral;
using Gtk;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Encapsulates the center transport controls (rewind, play/pause, and fast forward),
///     wired directly to <c>view.*</c> player commands via Blueprint <c>action-name</c>.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerCenterControlsView : View<Box>
{
    private bool _isLoading;
    private bool? _isPlaying;

    public void SetPlaybackState(bool isPlaying)
    {
        if (_isPlaying == isPlaying) return;
        _isPlaying = isPlaying;
        PlayerPlayPauseButton.SetIconName(isPlaying
            ? "media-playback-pause-symbolic"
            : "media-playback-start-symbolic");
        PlayerPlayPauseButton.SetTooltipText(isPlaying ? "Pause" : "Play");
    }

    public void SetLoading(bool isLoading)
    {
        if (_isLoading == isLoading) return;
        _isLoading = isLoading;
        PlayerRewindButton.SetVisible(!isLoading);
        PlayerPlayPauseButton.SetVisible(!isLoading);
        PlayerForwardButton.SetVisible(!isLoading);
        Root.SetCanTarget(!isLoading);
        if (Root.GetParent() is ViewHost host)
            host.CanTarget = !isLoading;
    }
}
