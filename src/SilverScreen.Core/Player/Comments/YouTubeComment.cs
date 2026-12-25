namespace SilverScreen.Core.Player.Comments;

public enum YouTubeCommentSort
{
    Top,
    Newest
}

public sealed record YouTubeComment(
    string Id,
    string AuthorName,
    string Text,
    string PublishedTimeText,
    long LikeCount,
    string? ParentId = null,
    int ReplyCount = 0,
    bool HasMoreReplies = false,
    string? AuthorAvatarUrl = null,
    bool IsLiked = false,
    bool CanLike = false,
    bool CanEdit = false,
    bool CanDelete = false,
    bool CanReply = false,
    bool IsEdited = false,
    bool CanTranslate = false)
{
    public string? GifUrl { get; init; }
}

public sealed record YouTubeCommentsResult(
    IReadOnlyList<YouTubeComment> Comments,
    bool IsSuccess,
    string StatusMessage,
    bool HasMore = false);

public sealed record YouTubeCommentActionResult(
    bool IsSuccess,
    string? ErrorMessage = null);

public sealed record YouTubeCommentPostResult(
    bool IsSuccess,
    YouTubeComment? Comment = null,
    string? ErrorMessage = null);

public sealed record YouTubeCommentTranslationResult(
    bool IsSuccess,
    string? TranslatedText = null,
    string? ErrorMessage = null);
