using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Browsing.Channel;

public interface IChannelLiveService
{
    Task<ChannelTabPage<VideoSummary>> GetLivePageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken);
}
