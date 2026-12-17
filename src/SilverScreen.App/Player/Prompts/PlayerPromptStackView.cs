using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Player;
using SilverScreen.Player.Timeline;
using Object = GObject.Object;

namespace SilverScreen.Player.Prompts;

/// <summary>
///     Unified prompt cards overlay for SponsorBlock manual skip and resume/restart prompts,
///     reactively bound to <see cref="PlayerViewModel.Prompt" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerPromptStackView(PlayerViewModel viewModel) : View<Box>
{
    private static readonly TimeSpan ResumePromptDuration =
        TimeSpan.FromMilliseconds(PlayerResumeState.DefaultResumePromptDurationMilliseconds);

    private static readonly TimeSpan SkipPromptDuration =
        TimeSpan.FromMilliseconds(PlayerSponsorBlockState.DefaultSkipPromptDurationMilliseconds);

    private ScopedDelay? _resumeHideDelay;
    private string? _skipButtonColorClass;
    private ScopedDelay? _skipHideDelay;

    protected override void OnInitialized()
    {
        HideRevealerImmediate(PlayerResumeRevealer);
        HideRevealerImmediate(PlayerRestartRevealer);
        HideRevealerImmediate(PlayerSponsorblockRevealer);
        SyncStackVisibility();

        SignalHandler<Object, Object.NotifySignalArgs> onResumeNotify = (_, _) =>
            HideIfCollapsed(PlayerResumeRevealer);
        SignalHandler<Object, Object.NotifySignalArgs> onRestartNotify = (_, _) =>
            HideIfCollapsed(PlayerRestartRevealer);
        SignalHandler<Object, Object.NotifySignalArgs> onSkipNotify = (_, _) =>
            HideIfCollapsed(PlayerSponsorblockRevealer);

        Object.NotifySignal.Connect(PlayerResumeRevealer, onResumeNotify, detail: "child-revealed");
        Object.NotifySignal.Connect(PlayerRestartRevealer, onRestartNotify, detail: "child-revealed");
        Object.NotifySignal.Connect(PlayerSponsorblockRevealer, onSkipNotify, detail: "child-revealed");

        ViewBindings.For(viewModel).Observe(static vm => vm.Prompt, ApplyPrompt);

        Lifetime.OnRetire(() =>
        {
            CancelResumeHide();
            CancelSkipHide();
            Object.NotifySignal.Disconnect(PlayerResumeRevealer, onResumeNotify);
            Object.NotifySignal.Disconnect(PlayerRestartRevealer, onRestartNotify);
            Object.NotifySignal.Disconnect(PlayerSponsorblockRevealer, onSkipNotify);
        });
    }

    private void ApplyPrompt(PlayerPromptState prompt)
    {
        ApplyResumePrompt(prompt.ResumeMode, prompt.ResumePosition);
        ApplySponsorBlockPrompt(prompt.ManualSkipSegment);
        SyncStackVisibility();
    }

    private void ApplyResumePrompt(ResumePromptMode mode, TimeSpan position)
    {
        CancelResumeHide();
        switch (mode)
        {
            case ResumePromptMode.Resume:
                var formatted = PlayerTimelineState.FormatTime(position);
                PlayerResumeLabel.SetText($"Resume from {formatted}");
                PlayerResumeButton.SetTooltipText($"Resume playback at {formatted} (Enter)");
                PlayerResumeRevealer.SetVisible(true);
                PlayerResumeRevealer.RevealChild = true;
                PlayerRestartRevealer.RevealChild = false;
                _resumeHideDelay = ViewAsync.Delay(ResumePromptDuration, () =>
                {
                    _resumeHideDelay = null;
                    if (!IsRetired) viewModel.DismissResumePrompt();
                });
                break;

            case ResumePromptMode.Restart:
                PlayerRestartLabel.SetText("Restart from beginning");
                PlayerRestartButton.SetTooltipText("Seek back to 0:00");
                PlayerRestartRevealer.SetVisible(true);
                PlayerRestartRevealer.RevealChild = true;
                PlayerResumeRevealer.RevealChild = false;
                _resumeHideDelay = ViewAsync.Delay(ResumePromptDuration, () =>
                {
                    _resumeHideDelay = null;
                    if (!IsRetired) viewModel.DismissResumePrompt();
                });
                break;

            default:
                CollapseRevealer(PlayerResumeRevealer);
                CollapseRevealer(PlayerRestartRevealer);
                break;
        }
    }

    private void ApplySponsorBlockPrompt(SponsorBlockSegment? segment)
    {
        CancelSkipHide();
        if (segment is null)
        {
            CollapseRevealer(PlayerSponsorblockRevealer);
            ClearSkipButtonColor();
            return;
        }

        var category = PlayerSponsorBlockState.GetSponsorBlockCategoryLabel(segment.Category);
        PlayerSponsorblockLabel.SetText($"Skip {category}");
        PlayerSponsorblockSkipButton.SetTooltipText($"Skip {category} (Enter)");
        SetSkipButtonColor(segment.Category);
        PlayerSponsorblockRevealer.SetVisible(true);
        PlayerSponsorblockRevealer.RevealChild = true;

        _skipHideDelay = ViewAsync.Delay(SkipPromptDuration, () =>
        {
            _skipHideDelay = null;
            if (!IsRetired) viewModel.DismissSponsorBlockPrompt();
        });
    }

    private void SyncStackVisibility()
    {
        var visible = PlayerSponsorblockRevealer.GetVisible() ||
                      PlayerResumeRevealer.GetVisible() ||
                      PlayerRestartRevealer.GetVisible();
        Root.SetVisible(visible);
        if (Root.GetParent() is not ViewHost host) return;
        host.SetVisible(visible);
        host.CanTarget = visible;
    }

    private void SetSkipButtonColor(string category)
    {
        ClearSkipButtonColor();
        var colorClass = PlayerSponsorBlockState.GetSponsorBlockButtonColorClass(category);
        PlayerSponsorblockSkipButton.AddCssClass(colorClass);
        _skipButtonColorClass = colorClass;
    }

    private void ClearSkipButtonColor()
    {
        if (_skipButtonColorClass is null) return;
        PlayerSponsorblockSkipButton.RemoveCssClass(_skipButtonColorClass);
        _skipButtonColorClass = null;
    }

    private void CancelResumeHide()
    {
        _resumeHideDelay?.Cancel();
        _resumeHideDelay = null;
    }

    private void CancelSkipHide()
    {
        _skipHideDelay?.Cancel();
        _skipHideDelay = null;
    }

    private static void HideRevealerImmediate(Revealer revealer)
    {
        revealer.RevealChild = false;
        revealer.SetVisible(false);
    }

    private static void CollapseRevealer(Revealer revealer)
    {
        revealer.RevealChild = false;
        if (!revealer.ChildRevealed)
            revealer.SetVisible(false);
    }

    private static void HideIfCollapsed(Revealer revealer)
    {
        if (revealer is { ChildRevealed: false, RevealChild: false })
            revealer.SetVisible(false);
    }

    private void OnSponsorBlockSkipButtonClicked()
    {
        viewModel.TrySkipManualSegment();
    }

    private void OnResumeButtonClicked()
    {
        viewModel.TryResume();
    }

    private void OnRestartButtonClicked()
    {
        viewModel.TryRestart();
    }

    private void OnRevealerVisibleChanged()
    {
        SyncStackVisibility();
    }
}
