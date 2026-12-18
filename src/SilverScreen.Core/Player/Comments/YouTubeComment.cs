namespace SilverScreen.Core.Player.Comments;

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
    bool IsEdited = false)
{
    public string? GifUrl { get; init; }
}