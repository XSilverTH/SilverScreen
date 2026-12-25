using Adw;
using Giral;
using Giral.Adwaita;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Player;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelPlaylistsView(
    IChannelPlaylistsService playlists,
    IThumbnailService thumbnails,
    IPlaybackModeRoutingService playback,
    INotificationService? notifications = null) : View<Bin>, IChannelSectionView
{
    private const string PlaylistIcon = "view-list-symbolic";
    private ChannelSectionList<ChannelPlaylist> _list = null!;

    public ScrolledWindow ScrolledWindow => _list.ScrolledWindow;
    public bool IsLoading => _list.IsLoading;
    public event EventHandler<bool>? RefreshLoadingChanged
    {
        add => _list.RefreshLoadingChanged += value;
        remove => _list.RefreshLoadingChanged -= value;
    }

    public void SetChannel(string channel, string name) => _list.SetChannel(channel, name);
    public Task RefreshAsync() => _list.RefreshAsync();
    public object? CaptureState() => _list.CaptureState();
    public void RestoreState(object? state) => _list.RestoreState(state);

    protected override void OnInitialized()
    {
        _list = new ChannelSectionList<ChannelPlaylist>(ViewAsync,
            new ChannelSectionList<ChannelPlaylist>.Copy(
                "No playlists", "This channel has no playlists to show.", "Could not load playlists", PlaylistIcon),
            playlists.GetPlaylistsPageAsync, CreateRow, static playlist => playlist.Id);
        Root.Child = _list.Widget;
        Lifetime.OnRetire(_list.Dispose);
    }

    private ActionRow CreateRow(ChannelPlaylist playlist, CancellationToken ct)
    {
        var title = string.IsNullOrWhiteSpace(playlist.Title) ? "Untitled playlist" : playlist.Title;
        var row = ChannelPlaylistRow.Create(title, ChannelPlaylistRow.FormatItemCount(playlist.ItemCount));
        ChannelRowAction.Add(row, "go-next-symbolic", $"Open playlist: {title}",
            () => ViewAsync.Run(dialogCt => OpenPlaylistAsync(playlist, dialogCt)));
        ChannelPlaylistRow.AddThumbnail(row, playlist.ThumbnailUrl, PlaylistIcon, thumbnails, ViewAsync, ct);
        return row;
    }

    private async Task OpenPlaylistAsync(ChannelPlaylist playlist, CancellationToken ct)
    {
        var result = await Root.ShowDialogAsync<ChannelPlaylistDialog, ChannelPlaylist, VideoSummary>(
            Context, playlist, cancellationToken: ct).ConfigureAwait(false);
        if (result is { HasResponse: true, Value: { } video })
            await UiHelpers.PlayAndToastAsync(playback, new PlaybackRequest([video]), notifications,
                "channel playlist", fallbackTitle: video.Title).ConfigureAwait(false);
    }
}
