using Giral;
using Gtk;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Player.Prompts;

/// <summary>
///     Encapsulates the prompt cards overlay for SponsorBlock skip buttons and resume/restart prompts.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerPromptStackView(
    PlaybackSession session,
    IPreferencesService preferences)
    : View<Box>
{
    private PlayerResumeController? _resumeController;

    public event EventHandler<TimeSpan>? SeekRequested;

    protected override void OnInitialized()
    {
        SyncStackVisibility();
        Lifetime.OnRetire(() => SeekRequested = null);
    }

    internal void AttachTimeline(Scale timeline, Overlay timelineOverlay)
    {
        _ = new PlayerSponsorBlockController(
            Lifetime,
            ViewAsync,
            session,
            preferences,
            timeline,
            timelineOverlay,
            PlayerSponsorblockRevealer,
            PlayerSponsorblockSkipButton,
            PlayerSponsorblockLabel);

        _resumeController = new PlayerResumeController(
            Lifetime,
            ViewAsync,
            session,
            PlayerResumeRevealer,
            PlayerResumeButton,
            PlayerResumeLabel,
            PlayerRestartRevealer,
            PlayerRestartButton,
            PlayerRestartLabel);
    }

    public bool TryConsumeSeekPrompt(out TimeSpan returnPosition)
    {
        if (_resumeController is not null)
            return _resumeController.TryConsumeSeekPrompt(out returnPosition);

        returnPosition = TimeSpan.Zero;
        return false;
    }

    private void SyncStackVisibility()
    {
        var visible = PlayerSponsorblockRevealer.GetVisible() ||
                      PlayerResumeRevealer.GetVisible() ||
                      PlayerRestartRevealer.GetVisible();
        Root.SetVisible(visible);
        if (Root.GetParent() is ViewHost host)
        {
            host.SetVisible(visible);
            host.CanTarget = visible;
        }
    }

    private void OnSponsorBlockSkipButtonClicked()
    {
        session.TrySkipManualSegment();
    }

    private void OnResumeButtonClicked()
    {
        if (_resumeController is not null && _resumeController.TryConsumeSeekPrompt(out var pos))
            SeekRequested?.Invoke(this, pos);
        else if (session is { ResumePosition: var resumePos } && resumePos > TimeSpan.Zero && session.TryResume())
            SeekRequested?.Invoke(this, resumePos);
    }

    private void OnRestartButtonClicked()
    {
        session.TryRestart();
    }

    private void OnRevealerVisibleChanged()
    {
        SyncStackVisibility();
    }
}