using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Player;
using Object = GObject.Object;

namespace SilverScreen.Player.Prompts;

internal sealed class PlayerSponsorBlockController
{
    private static readonly TimeSpan SkipPromptDuration =
        TimeSpan.FromMilliseconds(PlayerSponsorBlockState.DefaultSkipPromptDurationMilliseconds);

    private readonly AsyncScope _async;
    private readonly LifetimeScope _lifetime;
    private readonly PlaybackSession _session;
    private readonly Button _skipButton;
    private readonly Label _skipLabel;
    private readonly Revealer _skipRevealer;
    private ScopedDelay? _promptHideDelay;
    private string? _skipButtonColorClass;

    public PlayerSponsorBlockController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        PlaybackSession session,
        Revealer skipRevealer,
        Button skipButton,
        Label skipLabel)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _skipRevealer = skipRevealer;
        _skipButton = skipButton;
        _skipLabel = skipLabel;

        _skipRevealer.SetVisible(false);
        _skipRevealer.RevealChild = false;

        SignalHandler<Object, Object.NotifySignalArgs> onNotify = OnSkipRevealerNotify;
        Object.NotifySignal.Connect(_skipRevealer, onNotify, detail: "child-revealed");

        _session.SponsorBlockPromptChanged += OnPromptChanged;
        _session.SessionEnded += OnSessionEnded;
        _session.Failed += OnSessionFailed;

        _lifetime.OnRetire(() =>
        {
            Object.NotifySignal.Disconnect(_skipRevealer, onNotify);
            _session.SponsorBlockPromptChanged -= OnPromptChanged;
            _session.SessionEnded -= OnSessionEnded;
            _session.Failed -= OnSessionFailed;
            HideManualPrompt();
        });
    }

    private void OnPromptChanged(SponsorBlockSegment? segment)
    {
        _async.Post(() =>
        {
            if (segment is not null)
                ShowManualPrompt(segment);
            else
                HideManualPrompt();
        });
    }

    private void OnSessionEnded()
    {
        _async.Post(HideManualPrompt);
    }

    private void OnSessionFailed(string detail)
    {
        _async.Post(HideManualPrompt);
    }

    private void OnSkipRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (_skipRevealer is { ChildRevealed: false, RevealChild: false })
            _skipRevealer.SetVisible(false);
    }

    private void ShowManualPrompt(SponsorBlockSegment segment)
    {
        var category = PlayerSponsorBlockState.GetSponsorBlockCategoryLabel(segment.Category);
        _skipLabel.SetText($"Skip {category}");
        _skipButton.SetTooltipText($"Skip {category} (Enter)");
        SetSkipButtonColor(segment.Category);
        _skipRevealer.SetVisible(true);
        _skipRevealer.RevealChild = true;
        ClearPromptTimeout();
        _promptHideDelay = _async.Delay(SkipPromptDuration, () =>
        {
            _promptHideDelay = null;
            if (!_lifetime.IsActive) return;
            _skipRevealer.RevealChild = false;
            _session.DismissSponsorBlockPrompt();
        });
    }

    private void HideManualPrompt()
    {
        ClearPromptTimeout();
        _skipRevealer.RevealChild = false;
        if (!_skipRevealer.ChildRevealed) _skipRevealer.SetVisible(false);
        ClearSkipButtonColor();
    }

    private void ClearPromptTimeout()
    {
        _promptHideDelay?.Cancel();
        _promptHideDelay = null;
    }

    private void SetSkipButtonColor(string category)
    {
        ClearSkipButtonColor();
        var colorClass = PlayerSponsorBlockState.GetSponsorBlockButtonColorClass(category);
        _skipButton.AddCssClass(colorClass);
        _skipButtonColorClass = colorClass;
    }

    private void ClearSkipButtonColor()
    {
        if (_skipButtonColorClass is null) return;
        _skipButton.RemoveCssClass(_skipButtonColorClass);
        _skipButtonColorClass = null;
    }
}
