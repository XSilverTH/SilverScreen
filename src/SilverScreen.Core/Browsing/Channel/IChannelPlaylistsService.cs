namespace SilverScreen.Core.Browsing.Channel;

public interface IChannelPlaylistsService
{
    Task<ChannelTabPage<ChannelPlaylist>> GetPlaylistsPageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken);

    /// <returns>The playlist page, or <see langword="null"/> if the playlist itself is unavailable.</returns>
    Task<ChannelTabPage<ChannelPlaylistItem>?> GetItemsPageAsync(
        string playlistId, string? continuationToken, CancellationToken cancellationToken);
}
