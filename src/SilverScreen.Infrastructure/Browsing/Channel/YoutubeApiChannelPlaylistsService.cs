using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Continuations;

namespace SilverScreen.Infrastructure.Browsing.Channel;

public sealed class YoutubeApiChannelPlaylistsService(IYouTubeClientProvider clientProvider) : IChannelPlaylistsService
{
    public async Task<ChannelTabPage<ChannelPlaylist>> GetPlaylistsPageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken)
    {
        var client = clientProvider.GetClient().Channels;
        var page = continuationToken is null
            ? await client.GetPlaylistsPageAsync(channel, cancellationToken).ConfigureAwait(false)
            : await client
                .GetPlaylistsPageAsync(ChannelPlaylistsContinuation.Import(continuationToken), cancellationToken)
                .ConfigureAwait(false);

        var playlists = new ChannelPlaylist[page.Items.Count];
        for (var i = 0; i < playlists.Length; i++)
        {
            var playlist = page.Items[i];
            playlists[i] = new ChannelPlaylist(playlist.Id.Value, playlist.Title, playlist.ItemCount,
                ThumbnailResolutionSelector.SelectCardThumbnail(playlist.Thumbnails));
        }

        return new ChannelTabPage<ChannelPlaylist>(playlists, page.Next?.Export());
    }

    public async Task<ChannelTabPage<ChannelPlaylistItem>?> GetItemsPageAsync(
        string playlistId, string? continuationToken, CancellationToken cancellationToken)
    {
        var client = clientProvider.GetClient().Playlists;
        try
        {
            var page = continuationToken is null
                ? await client.GetItemsPageAsync(playlistId, cancellationToken).ConfigureAwait(false)
                : await client.GetItemsPageAsync(PlaylistItemsContinuation.Import(continuationToken), cancellationToken)
                    .ConfigureAwait(false);

            var items = new ChannelPlaylistItem[page.Items.Count];
            for (var i = 0; i < items.Length; i++)
            {
                var item = page.Items[i];
                var video = item is { IsAvailable: true, Video: { } playable }
                    ? YoutubeApiFeedHelpers.MapVideo(playable)
                    : null;
                items[i] = new ChannelPlaylistItem(item.DisplayTitle, video, item.UnavailableReason);
            }

            return new ChannelTabPage<ChannelPlaylistItem>(items, page.Next?.Export());
        }
        catch (YouTubeException ex) when (continuationToken is null &&
                                          ex is ResourceNotFoundException or ResourceUnavailableException
                                              or PermissionDeniedException)
        {
            return null;
        }
    }
}