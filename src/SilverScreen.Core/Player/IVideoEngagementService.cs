namespace SilverScreen.Core.Player;

/// <summary>Public engagement counts for a YouTube video.</summary>
public sealed record VideoEngagement(long? Likes, long? Dislikes);

public interface IVideoEngagementService
{
    Task<VideoEngagement?> GetEngagementAsync(string videoId, CancellationToken cancellationToken = default);
}
