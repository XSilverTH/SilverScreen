using Adw;
using Giral;
using Gtk;
using SilverScreen.Core.Browsing.Channel;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelPlaylistsView(IChannelPlaylistsService playlists)
    : View<Bin>, IChannelSectionView
{
    private const string PlaylistIcon = "view-list-symbolic";
    private ChannelSectionGrid<ChannelPlaylist> _grid = null!;

    public ScrolledWindow ScrolledWindow => _grid.ScrolledWindow;
    public bool IsLoading => _grid.IsLoading;

    public event EventHandler<bool>? RefreshLoadingChanged
    {
        add => _grid.RefreshLoadingChanged += value;
        remove => _grid.RefreshLoadingChanged -= value;
    }

    public void SetChannel(string channel, string name)
    {
        _grid.SetChannel(channel, name);
    }

    public Task RefreshAsync()
    {
        return _grid.RefreshAsync();
    }

    public object? CaptureState()
    {
        return _grid.CaptureState();
    }

    public void RestoreState(object? state)
    {
        _grid.RestoreState(state);
    }

    protected override void OnInitialized()
    {
        _grid = new ChannelSectionGrid<ChannelPlaylist>(
            ViewAsync,
            new ChannelSectionGrid<ChannelPlaylist>.Copy(
                "No playlists",
                "This channel has no playlists to show.",
                "Could not load playlists",
                "Loading more playlists…",
                PlaylistIcon),
            playlists.GetPlaylistsPageAsync,
            static playlist => playlist.Id,
            (grid, model) => ViewBindings.BindItems(grid)
                .ItemsSource(model)
                .Selection(ItemSelectionMode.None)
                .PreserveScroll()
                .Template<ChannelPlaylistCardView>()
                .Connect(),
            6);
        Root.Child = _grid.Widget;
        Lifetime.OnRetire(_grid.Dispose);
    }
}