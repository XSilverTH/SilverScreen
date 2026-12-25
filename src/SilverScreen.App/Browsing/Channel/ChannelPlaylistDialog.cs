using Adw;
using Giral;
using Giral.Adwaita;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Channel;

[View]
public sealed partial class ChannelPlaylistDialog(
    ChannelPlaylist playlist,
    DialogTicket<VideoSummary> ticket,
    IChannelPlaylistsService playlists,
    IThumbnailService thumbnails) : View<Dialog>
{
    protected override void OnInitialized()
    {
        Root.Title = string.IsNullOrWhiteSpace(playlist.Title) ? "Untitled playlist" : playlist.Title;
        PlaylistHeader.Title = Root.Title;
        PlaylistHeader.Subtitle = ChannelPlaylistRow.FormatItemCount(playlist.ItemCount) ?? string.Empty;

        var list = new ChannelSectionList<ChannelPlaylistItem>(ViewAsync,
            new ChannelSectionList<ChannelPlaylistItem>.Copy(
                "No videos to show", "YouTube didn’t return any videos for this playlist.",
                "Could not load playlist videos", "video-x-generic-symbolic"),
            FetchItemsAsync, CreateRow);
        PlaylistItemsHost.Child = list.Widget;
        Lifetime.OnRetire(list.Dispose);
        list.SetChannel(playlist.Id, playlist.Title);
    }

    private async Task<ChannelTabPage<ChannelPlaylistItem>> FetchItemsAsync(
        string playlistId, string? token, CancellationToken ct)
    {
        var page = await playlists.GetItemsPageAsync(playlistId, token, ct).ConfigureAwait(false);
        if (page is not null)
            return page;

        await ViewAsync.InvokeAsync(() => PlaylistStack.VisibleChildName = "unavailable", ct).ConfigureAwait(false);
        return new ChannelTabPage<ChannelPlaylistItem>([]);
    }

    private ActionRow CreateRow(ChannelPlaylistItem item, CancellationToken ct)
    {
        if (item.Video is { } video)
        {
            var title = string.IsNullOrWhiteSpace(item.Title) ? video.Title : item.Title;
            var row = ChannelPlaylistRow.Create(title, video.DisplayChannelName);
            ChannelRowAction.Add(row, "media-playback-start-symbolic", $"Play: {title}", () => ticket.Complete(video));
            ChannelPlaylistRow.AddThumbnail(row, video.ThumbnailUrl, "video-x-generic-symbolic", thumbnails, ViewAsync, ct);
            return row;
        }

        var unavailableTitle = string.IsNullOrWhiteSpace(item.Title) ? "Unavailable video" : item.Title;
        var subtitle = string.IsNullOrWhiteSpace(item.UnavailableReason) || item.UnavailableReason == unavailableTitle
            ? "Unavailable"
            : item.UnavailableReason;
        var unavailable = ChannelPlaylistRow.Create(unavailableTitle, subtitle);
        ChannelPlaylistRow.AddThumbnail(unavailable, null, "video-x-generic-symbolic", thumbnails, ViewAsync, ct);
        return unavailable;
    }
}
