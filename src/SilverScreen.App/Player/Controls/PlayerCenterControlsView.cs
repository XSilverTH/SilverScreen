using Giral;
using Gtk;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Center transport controls (rewind, play/pause, fast forward) reactively bound to
///     <see cref="PlayerViewModel" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerCenterControlsView(PlayerViewModel viewModel) : View<Box>
{
    protected override void OnInitialized()
    {
        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.IsPlaying, _ => ApplyPlaybackState());
        bindings.Observe(static vm => vm.IsEnded, _ => ApplyPlaybackState());
        bindings.Observe(static vm => vm.Loading, _ => ApplyVisibility());
        bindings.Observe(static vm => vm.Live, _ => ApplyVisibility());
        bindings.Observe(static vm => vm.HasMedia, _ => ApplyVisibility());
        ApplyVisibility();
    }

    private void ApplyPlaybackState()
    {
        if (viewModel.IsEnded)
        {
            PlayerPlayPauseButton.SetIconName("view-refresh-symbolic");
            PlayerPlayPauseButton.SetTooltipText("Restart");
            return;
        }

        var isPlaying = viewModel.IsPlaying;
        PlayerPlayPauseButton.SetIconName(isPlaying
            ? "media-playback-pause-symbolic"
            : "media-playback-start-symbolic");
        PlayerPlayPauseButton.SetTooltipText(isPlaying ? "Pause" : "Play");
    }

    private void ApplyVisibility()
    {
        var hidden = viewModel.Loading.IsLoading ||
                     viewModel.Loading.IsBuffering ||
                     (viewModel.Live.IsUpcoming && !viewModel.HasMedia);
        PlayerRewindButton.SetVisible(!hidden);
        PlayerPlayPauseButton.SetVisible(!hidden);
        PlayerForwardButton.SetVisible(!hidden);
        Root.SetCanTarget(!hidden);
        if (Root.GetParent() is ViewHost host)
            host.CanTarget = !hidden;
    }
}