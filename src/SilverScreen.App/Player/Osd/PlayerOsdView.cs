using Giral;
using Gtk;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Player.Osd;

/// <summary>
///     Encapsulates the on-screen display (OSD) notification pill for volume, seek, speed, and state changes.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerOsdView(IPreferencesService preferences) : View<Revealer>
{
    private PlayerOsdController? _osd;

    protected override void OnInitialized()
    {
        _osd = new PlayerOsdController(Lifetime, ViewAsync, preferences, Root, PlayerOsdIcon, PlayerOsdLabel);
    }

    public void ShowPlayPause(bool isPaused)
    {
        _osd?.ShowPlayPause(isPaused);
    }

    public void ShowVolume(double volume, bool isMuted)
    {
        _osd?.ShowVolume(volume, isMuted);
    }

    public void ShowSpeed(double speed)
    {
        _osd?.ShowSpeed(speed);
    }

    public void ShowSeek(int deltaSeconds)
    {
        _osd?.ShowSeek(deltaSeconds);
    }

    public void ShowSeekToBeginning()
    {
        _osd?.ShowSeekToBeginning();
    }

    public void ShowSubtitles(string state)
    {
        _osd?.ShowSubtitles(state);
    }

    public void ShowQueue(bool open)
    {
        _osd?.ShowQueue(open);
    }

    public void ShowVideoInfo(bool open)
    {
        _osd?.ShowVideoInfo(open);
    }

    public void ShowFullscreen(bool isFullscreen)
    {
        _osd?.ShowFullscreen(isFullscreen);
    }

    public void ShowNextVideo()
    {
        _osd?.ShowNextVideo();
    }

    public void ShowPreviousVideo()
    {
        _osd?.ShowPreviousVideo();
    }

    public void ShowResumed()
    {
        _osd?.ShowResumed();
    }

    public void ShowSkippedSponsor()
    {
        _osd?.ShowSkippedSponsor();
    }

    public void SetChromeVisible(bool visible)
    {
        _osd?.SetChromeVisible(visible);
    }

    public void HideImmediate()
    {
        _osd?.HideImmediate();
    }
}