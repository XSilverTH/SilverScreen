using Giral;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Player;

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

    private ResumePromptMode _activeResumeMode;
    private ScopedDelay? _resumeHideDelay;
    private string? _skipButtonColorClass;
    private ScopedDelay? _skipHideDelay;

    protected override void OnInitialized()
    {
        HideRevealerImmediate(PlayerResumeRevealer);
        HideRevealerImmediate(PlayerSponsorblockRevealer);
        SyncStackVisibility();

        PlayerResumeRevealer.BindAutoHideRevealer(Lifetime);
        PlayerSponsorblockRevealer.BindAutoHideRevealer(Lifetime);

        ViewBindings.For(viewModel).Observe(static vm => vm.Prompt, ApplyPrompt);

        Lifetime.OnRetire(() =>
        {
            CancelDelay(ref _resumeHideDelay);
            CancelDelay(ref _skipHideDelay);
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
        CancelDelay(ref _resumeHideDelay);
        _activeResumeMode = mode;

        if (mode == ResumePromptMode.None)
        {
            CollapseRevealer(PlayerResumeRevealer);
            return;
        }

        var isRestart = mode == ResumePromptMode.Restart;
        var formatted = isRestart ? null : PlayerTimelineState.FormatTime(position);

        PlayerResumeIcon.IconName = isRestart ? "view-refresh-symbolic" : "media-playback-start-symbolic";
        PlayerResumeLabel.SetText(isRestart ? "Restart from beginning" : $"Resume from {formatted}");
        PlayerResumeButton.SetTooltipText(isRestart ? "Seek back to 0:00" : $"Resume playback at {formatted} (Enter)");
        PlayerResumeButton.SetCssClass("player-resume-prompt-button", !isRestart);
        PlayerResumeButton.SetCssClass("player-resume-restart-button", isRestart);

        PlayerResumeRevealer.SetVisible(true);
        PlayerResumeRevealer.RevealChild = true;
        _resumeHideDelay = ViewAsync.Delay(ResumePromptDuration, () =>
        {
            _resumeHideDelay = null;
            if (!IsRetired) viewModel.DismissResumePrompt();
        });
    }

    private void ApplySponsorBlockPrompt(SponsorBlockSegment? segment)
    {
        CancelDelay(ref _skipHideDelay);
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

    private void SyncStackVisibility() =>
        Root.SetHostVisible(PlayerSponsorblockRevealer.GetVisible() || PlayerResumeRevealer.GetVisible(),
            syncCanTarget: true);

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

    private static void CancelDelay(ref ScopedDelay? delay)
    {
        delay?.Cancel();
        delay = null;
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

    private void OnSponsorBlockSkipButtonClicked()
    {
        viewModel.TrySkipManualSegment();
    }

    private void OnResumeButtonClicked()
    {
        if (_activeResumeMode == ResumePromptMode.Restart)
            viewModel.TryRestart();
        else
            viewModel.TryResume();
    }

    private void OnRevealerVisibleChanged()
    {
        SyncStackVisibility();
    }
}