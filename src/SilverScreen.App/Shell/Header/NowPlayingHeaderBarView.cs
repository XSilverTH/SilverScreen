using Giral;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Now-playing header bar controls: play/pause toggle and return-to-player button.
/// </summary>
[View(Composable = true)]
public sealed partial class NowPlayingHeaderBarView(
    IPlaybackModeRoutingService playback,
    INavigationService navigationService,
    IPreferencesService preferences)
    : View<Box>
{
    private static readonly ILogger Logger = Log.ForContext<NowPlayingHeaderBarView>();

    protected override void OnInitialized()
    {
        playback.PlaybackStateChanged += OnStateChanged;
        navigationService.PageChanged += OnStateChanged;
        Lifetime.OnRetire(() =>
        {
            playback.PlaybackStateChanged -= OnStateChanged;
            navigationService.PageChanged -= OnStateChanged;
        });

        UpdateState();
    }

    private void OnNowPlayingToggleClicked()
    {
        playback.TogglePauseAsync().FireAndForget(Logger);
    }

    private void OnNowPlayingReturnButtonClicked()
    {
        navigationService.NavigateToPlayer();
        if (preferences.GetPreferences().OpenInFullscreen && Root.GetRoot() is Window window)
            window.Fullscreen();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(UpdateState);
    }

    private void UpdateState()
    {
        var show = playback.HasMedia && navigationService.CurrentPage != NavigationPage.Player;
        Root.Visible = show;
        if (Root.GetParent() is ViewHost host)
            host.Visible = show;
        if (!show)
            return;

        if (playback.IsEnded)
        {
            NowPlayingToggle.IconName = "view-refresh-symbolic";
            NowPlayingToggle.TooltipText = "Restart";
            return;
        }

        var isPaused = playback.IsPaused;
        NowPlayingToggle.IconName = isPaused
            ? "media-playback-start-symbolic"
            : "media-playback-pause-symbolic";
        NowPlayingToggle.TooltipText = isPaused ? "Play" : "Pause";
    }
}