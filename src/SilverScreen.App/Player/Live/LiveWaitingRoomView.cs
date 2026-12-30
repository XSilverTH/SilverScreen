using System.Globalization;
using Giral;
using Gtk;
using SilverScreen.Common;
using Functions = GLib.Functions;

namespace SilverScreen.Player.Live;

[View(Composable = true)]
public sealed partial class LiveWaitingRoomView(PlayerViewModel viewModel)
    : View<Box>
{
    private bool _suppressToggles;
    private uint _tickTimerId;

    protected override void OnInitialized()
    {
        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.Live, _ => SyncState());
        bindings.Observe(static vm => vm.CurrentVideo, _ => SyncState());
        bindings.Observe(static vm => vm.HasMedia, _ => SyncState());

        SyncState();

        Lifetime.OnRetire(StopTimer);
    }

    private void SyncState()
    {
        var live = viewModel.Live;
        var show = live.IsUpcoming && !viewModel.HasMedia && viewModel.Error is null;
        Root.SetHostVisible(show, true);

        if (!show)
        {
            StopTimer();
            return;
        }

        WaitingKindPill.Visible = live.IsPremiere;
        WaitingTitleLabel.SetText(viewModel.CurrentVideo?.Title ?? string.Empty);
        WaitingChannelLabel.SetText(viewModel.CurrentVideo?.DisplayChannelName ?? string.Empty);

        _suppressToggles = true;
        WaitingNotifyButton.Active = live.WaitingNotify;
        WaitingAutoplayButton.Active = live.WaitingAutoPlay;
        _suppressToggles = false;

        UpdateCountdown();
        EnsureTimer();
    }

    private void UpdateCountdown()
    {
        var live = viewModel.Live;
        if (live.ScheduledStartTime is { } start)
        {
            var remaining = start - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                WaitingCountdownLabel.SetText("00:00:00");
            else if (remaining.TotalHours >= 24)
                WaitingCountdownLabel.SetText(
                    $"{remaining.Days}d {remaining.Hours:D2}:{remaining.Minutes:D2}:{remaining.Seconds:D2}");
            else
                WaitingCountdownLabel.SetText(
                    $"{(int)remaining.TotalHours:D2}:{remaining.Minutes:D2}:{remaining.Seconds:D2}");

            var localTime = start.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
            var meta = live.ConcurrentViewers is { } viewers and > 0
                ? $"{localTime} · {PresentationFormatting.FormatCompactNumber(viewers)}"
                : localTime;
            WaitingMetaLabel.SetText(meta);
            WaitingMetaLabel.Visible = true;
        }
        else
        {
            WaitingCountdownLabel.SetText("--:--:--");
            if (live.ConcurrentViewers is { } viewers and > 0)
            {
                WaitingMetaLabel.SetText(PresentationFormatting.FormatCompactNumber(viewers));
                WaitingMetaLabel.Visible = true;
            }
            else
            {
                WaitingMetaLabel.Visible = false;
            }
        }
    }

    private void EnsureTimer()
    {
        if (_tickTimerId != 0) return;
        _tickTimerId = Functions.TimeoutAddSeconds(0, 1, () =>
        {
            if (!Lifetime.IsActive || !Root.Visible)
            {
                _tickTimerId = 0;
                return false;
            }

            UpdateCountdown();
            return true;
        });
    }

    private void StopTimer()
    {
        if (_tickTimerId == 0) return;
        Functions.SourceRemove(_tickTimerId);
        _tickTimerId = 0;
    }

    private void OnNotifyToggled(ToggleButton sender, EventArgs args)
    {
        if (_suppressToggles) return;
        if (sender.Active != viewModel.Live.WaitingNotify)
            viewModel.ToggleWaitingNotify();
    }

    private void OnAutoPlayToggled(ToggleButton sender, EventArgs args)
    {
        if (_suppressToggles) return;
        if (sender.Active != viewModel.Live.WaitingAutoPlay)
            viewModel.ToggleWaitingAutoPlay();
    }
}