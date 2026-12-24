namespace SilverScreen.Core.Player;

public enum VideoVote
{
    Dislike = -1,
    Like = 1
}

public enum YouTubeRatingState
{
    None,
    Like,
    Dislike
}

public interface IYouTubeRatingService
{
    Task<YouTubeRatingState> GetRatingStateAsync(string videoId, CancellationToken cancellationToken = default);

    Task<bool> SubmitVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default);

    Task<bool> RemoveVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default);
}
