using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Player;
using Object = GObject.Object;

namespace SilverScreen.Player.Prompts;

internal sealed class PlayerResumeController
{
    private static readonly TimeSpan PromptDuration =
        TimeSpan.FromMilliseconds(PlayerResumeState.DefaultResumePromptDurationMilliseconds);

    private readonly AsyncScope _async;

    private readonly LifetimeScope _lifetime;
    private readonly Button _restartButton;
    private readonly Label _restartLabel;
    private readonly Revealer _restartRevealer;
    private readonly Button _resumeButton;
    private readonly Label _resumeLabel;
    private readonly Revealer _resumeRevealer;
    private readonly PlaybackSession _session;
    private ScopedDelay? _promptHideDelay;
    private TimeSpan? _seekPromptPosition;

    public PlayerResumeController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        PlaybackSession session,
        Revealer resumeRevealer,
        Button resumeButton,
        Label resumeLabel,
        Revealer restartRevealer,
        Button restartButton,
        Label restartLabel)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _resumeRevealer = resumeRevealer;
        _resumeButton = resumeButton;
        _resumeLabel = resumeLabel;
        _restartRevealer = restartRevealer;
        _restartButton = restartButton;
        _restartLabel = restartLabel;

        _resumeRevealer.SetVisible(false);
        _resumeRevealer.RevealChild = false;
        _restartRevealer.SetVisible(false);
        _restartRevealer.RevealChild = false;

        SignalHandler<Object, Object.NotifySignalArgs> onResumeNotify = OnResumeRevealerNotify;
        SignalHandler<Object, Object.NotifySignalArgs> onRestartNotify = OnRestartRevealerNotify;
        Object.NotifySignal.Connect(_resumeRevealer, onResumeNotify, detail: "child-revealed");
        Object.NotifySignal.Connect(_restartRevealer, onRestartNotify, detail: "child-revealed");

        _session.ResumePromptChanged += OnResumePromptChanged;
        _session.SessionEnded += OnSessionEnded;
        _session.Failed += OnSessionFailed;

        _lifetime.OnRetire(() =>
        {
            Object.NotifySignal.Disconnect(_resumeRevealer, onResumeNotify);
            Object.NotifySignal.Disconnect(_restartRevealer, onRestartNotify);
            _session.ResumePromptChanged -= OnResumePromptChanged;
            _session.SessionEnded -= OnSessionEnded;
            _session.Failed -= OnSessionFailed;
            HidePrompt();
        });
    }

    private void OnResumeRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (_resumeRevealer is { ChildRevealed: false, RevealChild: false })
            _resumeRevealer.SetVisible(false);
    }

    private void OnRestartRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (_restartRevealer is { ChildRevealed: false, RevealChild: false })
            _restartRevealer.SetVisible(false);
    }

    private void OnResumePromptChanged(ResumePromptMode mode, TimeSpan position)
    {
        _async.Post(() =>
        {
            switch (mode)
            {
                case ResumePromptMode.Resume:
                    ShowResumePrompt(position);
                    break;
                case ResumePromptMode.Restart:
                    ShowRestartPrompt();
                    break;
                default:
                    HidePrompt();
                    break;
            }
        });
    }

    private void OnSessionEnded()
    {
        _async.Post(HidePrompt);
    }

    private void OnSessionFailed(string detail)
    {
        _async.Post(HidePrompt);
    }

    private void SchedulePromptHide(bool dismissSessionPrompt = true)
    {
        ClearPromptTimeout();
        _promptHideDelay = _async.Delay(PromptDuration, () =>
        {
            _promptHideDelay = null;
            if (!_lifetime.IsActive) return;
            _resumeRevealer.RevealChild = false;
            _restartRevealer.RevealChild = false;
            _seekPromptPosition = null;
            if (dismissSessionPrompt)
                _session.DismissResumePrompt();
        });
    }

    public bool TryConsumeSeekPrompt(out TimeSpan position)
    {
        if (_seekPromptPosition is { } seekPosition)
        {
            position = seekPosition;
            _seekPromptPosition = null;
            return true;
        }

        position = TimeSpan.Zero;
        return false;
    }

    private void ShowResumePrompt(TimeSpan resumePosition)
    {
        _seekPromptPosition = null;
        _resumeLabel.SetText($"Resume from {PlayerTimelineState.FormatTime(resumePosition)}");
        _resumeButton.SetTooltipText($"Resume playback at {PlayerTimelineState.FormatTime(resumePosition)} (Enter)");
        _resumeRevealer.SetVisible(true);
        _resumeRevealer.RevealChild = true;
        _restartRevealer.RevealChild = false;
        SchedulePromptHide();
    }

    private void ShowRestartPrompt()
    {
        _seekPromptPosition = null;
        _restartLabel.SetText("Restart from beginning");
        _restartButton.SetTooltipText("Seek back to 0:00");
        _restartRevealer.SetVisible(true);
        _restartRevealer.RevealChild = true;
        _resumeRevealer.RevealChild = false;
        SchedulePromptHide();
    }

    private void HidePrompt()
    {
        ClearPromptTimeout();
        _seekPromptPosition = null;
        _resumeRevealer.RevealChild = false;
        _restartRevealer.RevealChild = false;
        if (!_resumeRevealer.ChildRevealed) _resumeRevealer.SetVisible(false);
        if (!_restartRevealer.ChildRevealed) _restartRevealer.SetVisible(false);
    }

    private void ClearPromptTimeout()
    {
        _promptHideDelay?.Cancel();
        _promptHideDelay = null;
    }
}