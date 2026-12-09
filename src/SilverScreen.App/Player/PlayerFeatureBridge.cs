using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Player.RichText;
using Window = Gtk.Window;

namespace SilverScreen.Player;

/// <summary>
///     Feature-scoped bridge owned by <see cref="EmbeddedPlayerView" /> allowing its
///     declaratively composed child views and services to invoke host callbacks without
///     circular constructor dependencies.
/// </summary>
public sealed class PlayerFeatureBridge
{
    public Func<Window?> GetHostWindow { get; set; } = static () => null;
    public Action PresentPlayer { get; set; } = static () => { };
    public Action ReturnToShell { get; set; } = static () => { };
    public Action RegisterChromeActivity { get; set; } = static () => { };
    public Action CloseComments { get; set; } = static () => { };
    public Action<string> OpenExternalLink { get; set; } = static _ => { };
    public Func<PlaybackRequest, Task<string>> PresentRequestAsync { get; set; } = static _ => Task.FromResult(string.Empty);
    public Action<VideoSummary>? PlayVideoRequested { get; set; }
}

internal sealed class EmbeddedPlayerPlaybackBridge(PlayerFeatureBridge bridge) : IPlaybackService
{
    public Task<string> PlayAsync(PlaybackRequest request) => bridge.PresentRequestAsync(request);
}
