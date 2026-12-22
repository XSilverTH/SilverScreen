using SilverScreen.Core.Player.Comments;

namespace SilverScreen.Core.Browsing.Posts;

public sealed record YouTubePostsPage(
    IReadOnlyList<YouTubePost> Posts,
    string? NextContinuationToken = null,
    bool IsSuccess = true,
    string? StatusMessage = null)
{
    public static YouTubePostsPage Empty { get; } = new([]);

    public static YouTubePostsPage Failed(string statusMessage)
    {
        return new YouTubePostsPage([], null, false, statusMessage);
    }
}

public sealed record YouTubePostResult(
    YouTubePost? Post,
    bool IsSuccess,
    string? StatusMessage = null)
{
    public static YouTubePostResult Failed(string statusMessage)
    {
        return new YouTubePostResult(null, false, statusMessage);
    }
}

public sealed record YouTubePostActionResult(
    bool IsSuccess,
    YouTubePost? UpdatedPost = null,
    string? ErrorMessage = null);

/// <summary>
///     Loads YouTube channel community posts, standalone posts, post comments, and performs
///     authenticated viewer interactions (likes, dislikes, poll votes, and quiz answers).
/// </summary>
public interface IPostService
{
    Task<YouTubePostsPage> GetChannelPostsAsync(
        string channelUrl,
        string? continuationToken = null,
        CancellationToken cancellationToken = default);

    Task<YouTubePostResult> GetPostAsync(
        string postIdOrUrl,
        CancellationToken cancellationToken = default);

    Task<YouTubePostActionResult> SetLikeAsync(
        string postId,
        bool like,
        CancellationToken cancellationToken = default);

    Task<YouTubePostActionResult> SetDislikeAsync(
        string postId,
        bool dislike,
        CancellationToken cancellationToken = default);

    Task<YouTubePostActionResult> VotePollAsync(
        string postId,
        int choiceIndex,
        CancellationToken cancellationToken = default);

    Task<YouTubePostActionResult> UnvotePollAsync(
        string postId,
        CancellationToken cancellationToken = default);

    Task<YouTubePostActionResult> AnswerQuizAsync(
        string postId,
        int choiceIndex,
        CancellationToken cancellationToken = default);

    IYouTubeCommentService CreatePostCommentService();

    /// <summary>Raised when a post is updated via a mutation or detail refresh so open views stay in sync.</summary>
    event EventHandler<YouTubePost>? PostUpdated
    {
        add { }
        remove { }
    }
}
