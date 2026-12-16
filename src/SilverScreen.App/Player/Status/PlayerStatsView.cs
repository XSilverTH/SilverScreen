using Giral;
using Gtk;
using SilverScreen.Core.Player;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Status;

internal sealed class PlayerStatsProvider(LibMpvPlayer player) : IPlayerStatsProvider
{
    public PlaybackStats? GetPlaybackStats(bool includeTracks = false)
    {
        return player.GetPlaybackStats(includeTracks);
    }
}

/// <summary>
///     Encapsulates the "Stats for Nerds" technical telemetry revealer overlay.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerStatsView(LibMpvPlayer player) : View<Revealer>
{
    private PlayerStatsController? _statsController;

    public bool IsOpen => _statsController?.IsOpen ?? false;

    protected override void OnInitialized()
    {
        _statsController = new PlayerStatsController(
            Lifetime, ViewAsync, new PlayerStatsProvider(player), Root, PlayerStatsLabel);
    }

    public bool HandleKeyPress(uint keyVal)
    {
        return _statsController?.HandleKeyPress(keyVal) ?? false;
    }

    public void Toggle()
    {
        _statsController?.Toggle();
    }

    public void Close()
    {
        _statsController?.Close();
    }
}