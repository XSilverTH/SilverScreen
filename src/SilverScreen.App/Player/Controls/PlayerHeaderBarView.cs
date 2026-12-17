using Giral;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Downloads;
using HeaderBar = Adw.HeaderBar;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Player overlay header bar reactively bound to <see cref="PlayerViewModel" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerHeaderBarView(
    PlayerViewModel viewModel,
    IPreferencesService preferences,
    IDownloadService? downloads = null,
    INotificationService? notifications = null)
    : View<HeaderBar>
{
    private DownloadActionHelper.PresetPopoverHandle? _downloadPopover;

    public bool IsPopoverOpen => _downloadPopover is not null;

    protected override void OnInitialized()
    {
        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.CurrentVideo, UpdateDownloadButtonVisibility);
        bindings.Observe(static vm => vm.IsFullscreen, ApplyFullscreen);

        Lifetime.OnRetire(() =>
        {
            _downloadPopover?.Dispose();
            _downloadPopover = null;
        });
    }

    private void ApplyFullscreen(bool isFullscreen)
    {
        PlayerFullscreenButton.SetIconName(isFullscreen ? "view-restore-symbolic" : "view-fullscreen-symbolic");
        PlayerFullscreenButton.SetTooltipText(isFullscreen ? "Exit fullscreen" : "Toggle fullscreen");
    }

    private void UpdateDownloadButtonVisibility(VideoSummary? video)
    {
        PlayerDownloadButton.Visible = downloads is not null &&
                                       video is { Id: { } id } &&
                                       PlaybackRequest.LooksLikeYouTubeVideoId(id);
    }

    private void OnBackButtonClicked()
    {
        viewModel.ReturnToShell();
    }

    private void OnDownloadButtonClicked()
    {
        if (downloads is null || viewModel.CurrentVideo is null)
            return;

        DownloadActionHelper.HandleButtonTrigger(
            PlayerDownloadButton,
            Context,
            () => viewModel.CurrentVideo is { } v ? [v] : [],
            preferences,
            downloads,
            notifications,
            ref _downloadPopover);
    }
}
