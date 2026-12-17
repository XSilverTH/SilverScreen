using Adw;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Player;
using Object = GObject.Object;

namespace SilverScreen.Player.Status;

/// <summary>
///     "Stats for Nerds" technical telemetry revealer overlay reactively bound to
///     <see cref="PlayerViewModel.IsStatsOpen" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerStatsView(PlayerViewModel viewModel) : View<Revealer>
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(350);
    private static readonly ILogger Logger = Log.ForContext<PlayerStatsView>();

    private int _currentPage = 1;
    private ScopedOperation<(int Page, string Accent), (int Page, string Markup)>? _refreshOp;
    private IDisposable? _refreshTimer;

    public bool IsOpen => viewModel.IsStatsOpen;

    protected override void OnInitialized()
    {
        Root.SetVisible(false);
        Root.RevealChild = false;

        _refreshOp = ViewAsync.LatestWins<(int Page, string Accent), (int Page, string Markup)>(
            (input, ct) => Task.Run(() =>
            {
                var stats = viewModel.GetPlaybackStats(includeTracks: input.Page == 3);
                var markup = stats is null
                    ? "<span foreground=\"#9a9996\">No media loaded or playback inactive.</span>"
                    : input.Page switch
                    {
                        1 => PlaybackStatsFormatter.FormatOverviewPageMarkup(stats, input.Accent),
                        2 => PlaybackStatsFormatter.FormatPerformancePageMarkup(stats, input.Accent),
                        3 => PlaybackStatsFormatter.FormatTracksPageMarkup(stats, input.Accent),
                        4 => PlaybackStatsFormatter.FormatEnginePageMarkup(stats, input.Accent),
                        _ => PlaybackStatsFormatter.FormatOverviewPageMarkup(stats, input.Accent)
                    };
                return (input.Page, markup);
            }, ct),
            result =>
            {
                if (!IsRetired && viewModel.IsStatsOpen && Root.GetVisible() && _currentPage == result.Page)
                    PlayerStatsLabel.SetMarkup(result.Markup);
            },
            onError: ex => Logger.Warning(ex, "Failed to refresh playback stats markup"));

        SignalHandler<Object, Object.NotifySignalArgs> onNotify = OnRevealerNotify;
        SignalHandler<Widget> onUnmap = (_, _) => viewModel.SetStatsOpen(false);
        Object.NotifySignal.Connect(Root, onNotify, detail: "child-revealed");
        Root.OnUnmap += onUnmap;

        ViewBindings.For(viewModel).Observe(static vm => vm.IsStatsOpen, ApplyOpenState);

        Lifetime.OnRetire(() =>
        {
            StopTimer();
            Object.NotifySignal.Disconnect(Root, onNotify);
            Root.OnUnmap -= onUnmap;
            Root.RevealChild = false;
            Root.SetVisible(false);
        });
    }

    public void CycleOrOpen()
    {
        if (!viewModel.IsStatsOpen)
        {
            _currentPage = 1;
            viewModel.SetStatsOpen(true);
        }
        else if (_currentPage < 4)
        {
            _currentPage++;
            RefreshContent();
        }
        else
        {
            viewModel.SetStatsOpen(false);
        }
    }

    public bool HandleKeyPress(uint keyVal)
    {
        if (!viewModel.IsStatsOpen) return false;

        var page = keyVal switch
        {
            0x31 or 0xFFB1 => 1,
            0x32 or 0xFFB2 => 2,
            0x33 or 0xFFB3 => 3,
            0x34 or 0xFFB4 => 4,
            _ => 0
        };
        if (page == 0) return false;

        _currentPage = page;
        RefreshContent();
        return true;
    }

    private void ApplyOpenState(bool open)
    {
        if (open)
        {
            Root.SetVisible(true);
            Root.RevealChild = true;
            RefreshContent();
            StartTimer();
        }
        else
        {
            Root.RevealChild = false;
            if (!Root.ChildRevealed) Root.SetVisible(false);
            StopTimer();
        }
    }

    private void OnRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (Root is not { ChildRevealed: false, RevealChild: false }) return;
        Root.SetVisible(false);
        StopTimer();
    }

    private void RefreshContent()
    {
        if (IsRetired || !viewModel.IsStatsOpen || !Root.GetVisible())
            return;
        _refreshOp?.Trigger((_currentPage, GetAccentColorHex()));
    }

    private void StartTimer()
    {
        StopTimer();
        _refreshTimer = ViewAsync.Repeat(RefreshInterval, () =>
        {
            if (IsRetired || !viewModel.IsStatsOpen || !Root.GetVisible())
            {
                StopTimer();
                return;
            }

            RefreshContent();
        });
    }

    private void StopTimer()
    {
        _refreshTimer?.Dispose();
        _refreshTimer = null;
    }

    private static string GetAccentColorHex()
    {
        try
        {
            var rgba = StyleManager.GetDefault().AccentColorRgba;
            var r = (int)Math.Round(Math.Clamp(rgba.Red, 0, 1) * 255);
            var g = (int)Math.Round(Math.Clamp(rgba.Green, 0, 1) * 255);
            var b = (int)Math.Round(Math.Clamp(rgba.Blue, 0, 1) * 255);
            return $"#{r:X2}{g:X2}{b:X2}";
        }
        catch
        {
            return "#78aeed";
        }
    }
}
