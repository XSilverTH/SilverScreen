using Adw;
using Giral;
using Gtk;
using SilverScreen.Core.Browsing.Channel;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelFeaturedChannelsView(IChannelFeaturedChannelsService service)
    : View<Bin>, IChannelSectionView
{
    private ChannelSectionGrid<FeaturedChannel> _grid = null!;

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
        _grid = new ChannelSectionGrid<FeaturedChannel>(
            ViewAsync,
            new ChannelSectionGrid<FeaturedChannel>.Copy(
                "No featured channels",
                "This creator has not featured any channels.",
                "Could not load featured channels",
                "Loading more channels…",
                "system-users-symbolic"),
            service.GetPageAsync,
            static channel => channel.Url,
            (grid, model) => ViewBindings.BindItems(grid)
                .ItemsSource(model)
                .Selection(ItemSelectionMode.None)
                .PreserveScroll()
                .Template<ChannelFeaturedCardView>()
                .Connect(),
            4);
        Root.Child = _grid.Widget;
        Lifetime.OnRetire(_grid.Dispose);
    }
}