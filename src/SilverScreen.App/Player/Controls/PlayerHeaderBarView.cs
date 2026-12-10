using Giral;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Downloads;
using HeaderBar = Adw.HeaderBar;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Encapsulates the player overlay header bar with back navigation, download action, and fullscreen toggle buttons.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerHeaderBarView(
    PlayerFeatureBridge bridge,
    IPreferencesService preferences,
    IDownloadService? downloads = null,
    INotificationService? notifications = null)
    : View<HeaderBar>
{
    private VideoSummary? _currentVideo;
    private DownloadActionHelper.PresetPopoverHandle? _downloadPopover;

    public bool IsPopoverOpen => _downloadPopover is not null;

    protected override void OnInitialized()
    {
        UpdateDownloadButtonVisibility();
        Lifetime.OnRetire(() =>
        {
            _downloadPopover?.Dispose();
            _downloadPopover = null;
        });
    }

    public void UpdateCurrentVideo(VideoSummary? video)
    {
        _currentVideo = video;
        UpdateDownloadButtonVisibility();
    }

    public void SetFullscreen(bool isFullscreen)
    {
        PlayerFullscreenButton.SetIconName(isFullscreen ? "view-restore-symbolic" : "view-fullscreen-symbolic");
        PlayerFullscreenButton.SetTooltipText(isFullscreen ? "Exit fullscreen" : "Toggle fullscreen");
    }

    private void UpdateDownloadButtonVisibility()
    {
        PlayerDownloadButton.Visible = downloads is not null &&
                                       _currentVideo is { Id: { } id } &&
                                       PlaybackRequest.LooksLikeYouTubeVideoId(id);
    }

    private void OnBackButtonClicked()
    {
        bridge.ReturnToShell();
    }

    private void OnDownloadButtonClicked()
    {
        if (downloads is null || _currentVideo is null)
            return;

        DownloadActionHelper.HandleButtonTrigger(
            PlayerDownloadButton,
            Context,
            () => _currentVideo is { } v ? [v] : [],
            preferences,
            downloads,
            notifications,
            ref _downloadPopover);
    }
}