using Adw;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Player;
using Object = GObject.Object;

namespace SilverScreen.Player.Status;

internal interface IPlayerStatsProvider
{
    PlaybackStats? GetPlaybackStats(bool includeTracks = false);
}

internal sealed class PlayerStatsController
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(350);
    private static readonly ILogger Logger = Log.ForContext<PlayerStatsController>();
    private readonly AsyncScope _async;

    private readonly Label _label;
    private readonly LifetimeScope _lifetime;
    private readonly ScopedOperation<(int Page, string Accent), (int Page, string Markup)> _refreshOp;
    private readonly Revealer _revealer;
    private readonly Func<bool, PlaybackStats?> _statsProvider;
    private IDisposable? _refreshTimer;

    private PlayerStatsController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        Func<bool, PlaybackStats?> statsProvider,
        Revealer revealer,
        Label label)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _statsProvider = statsProvider ?? throw new ArgumentNullException(nameof(statsProvider));
        _revealer = revealer ?? throw new ArgumentNullException(nameof(revealer));
        _label = label ?? throw new ArgumentNullException(nameof(label));

        _revealer.SetVisible(false);
        _revealer.RevealChild = false;

        _refreshOp = _async.LatestWins<(int Page, string Accent), (int Page, string Markup)>(
            (input, ct) => Task.Run(() =>
            {
                var stats = _statsProvider(input.Page == 3);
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
                if (_lifetime.IsActive && IsOpen && _revealer.GetVisible() && CurrentPage == result.Page)
                    _label.SetMarkup(result.Markup);
            },
            onError: ex => Logger.Warning(ex, "Failed to refresh playback stats markup"));

        SignalHandler<Object, Object.NotifySignalArgs> onNotify = OnRevealerNotify;
        SignalHandler<Widget> onUnmap = OnRevealerUnmap;
        Object.NotifySignal.Connect(_revealer, onNotify, detail: "child-revealed");
        _revealer.OnUnmap += onUnmap;

        _lifetime.OnRetire(() =>
        {
            IsOpen = false;
            StopTimer();
            Object.NotifySignal.Disconnect(_revealer, onNotify);
            _revealer.OnUnmap -= onUnmap;
            _revealer.RevealChild = false;
            _revealer.SetVisible(false);
        });
    }

    public PlayerStatsController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        IPlayerStatsProvider statsProvider,
        Revealer revealer,
        Label label)
        : this(lifetime, asyncScope,
            (statsProvider ?? throw new ArgumentNullException(nameof(statsProvider))).GetPlaybackStats,
            revealer, label)
    {
    }

    public bool IsOpen { get; private set; }
    private int CurrentPage { get; set; } = 1;

    private void OnRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (_revealer is { ChildRevealed: false, RevealChild: false })
        {
            _revealer.SetVisible(false);
            StopTimer();
        }
    }

    private void OnRevealerUnmap(Widget sender, EventArgs args)
    {
        Close();
    }

    private static string GetAccentColorHex()
    {
        try
        {
            var sm = StyleManager.GetDefault();
            var rgba = sm.AccentColorRgba;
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

    private void Show()
    {
        if (!_lifetime.IsActive || IsOpen) return;

        IsOpen = true;
        _revealer.SetVisible(true);
        _revealer.RevealChild = true;
        RefreshContent();
        StartTimer();
    }

    public void Close()
    {
        if (!_lifetime.IsActive || !IsOpen) return;

        IsOpen = false;
        _revealer.RevealChild = false;
        if (!_revealer.ChildRevealed) _revealer.SetVisible(false);
        StopTimer();
    }

    public void Toggle()
    {
        if (!IsOpen)
        {
            CurrentPage = 1;
            Show();
        }
        else
        {
            CyclePage();
        }
    }

    private void CyclePage()
    {
        if (!IsOpen)
        {
            Show();
            return;
        }

        if (CurrentPage < 4)
        {
            CurrentPage++;
            RefreshContent();
        }
        else
        {
            Close();
        }
    }

    private void SetPage(int page)
    {
        if (page is < 1 or > 4) return;
        CurrentPage = page;
        if (!IsOpen) Show();
        else RefreshContent();
    }

    public bool HandleKeyPress(uint keyVal)
    {
        if (!IsOpen) return false;

        switch (keyVal)
        {
            case 0x31 or 0xFFB1:
                SetPage(1);
                return true;
            case 0x32 or 0xFFB2:
                SetPage(2);
                return true;
            case 0x33 or 0xFFB3:
                SetPage(3);
                return true;
            case 0x34 or 0xFFB4:
                SetPage(4);
                return true;
            default:
                return false;
        }
    }

    private void RefreshContent()
    {
        if (!_lifetime.IsActive || !IsOpen || !_revealer.GetVisible())
            return;
        _refreshOp.Trigger((CurrentPage, GetAccentColorHex()));
    }

    private void StartTimer()
    {
        StopTimer();
        _refreshTimer = _async.Repeat(RefreshInterval, () =>
        {
            if (!_lifetime.IsActive || !IsOpen || !_revealer.GetVisible())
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
}