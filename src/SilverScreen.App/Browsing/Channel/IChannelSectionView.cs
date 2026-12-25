using Gtk;

namespace SilverScreen.Browsing.Channel;

internal interface IChannelSectionView
{
    ScrolledWindow ScrolledWindow { get; }
    bool IsLoading { get; }
    event EventHandler<bool>? RefreshLoadingChanged;

    void SetChannel(string channel, string name);
    Task RefreshAsync();
    object? CaptureState();
    void RestoreState(object? state);
}
