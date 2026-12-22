using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Browsing.Posts;

/// <summary>
///     Represents a single segment of rich text within a YouTube post body.
/// </summary>
public sealed record YouTubePostTextRun(
    string Text,
    string? Url = null,
    string? ChannelId = null,
    string? VideoId = null,
    bool IsHashtag = false);

/// <summary>
///     Represents an image attached to a post, with both a display-sized URL and an optional full-resolution URL.
/// </summary>
public sealed record YouTubePostImage(
    string Url,
    string? FullUrl = null,
    int Width = 0,
    int Height = 0)
{
    public string BestFullUrl => string.IsNullOrWhiteSpace(FullUrl) ? Url : FullUrl;
}

/// <summary>
///     Abstract base record for attachments embedded inside a YouTube post.
/// </summary>
public abstract record YouTubePostAttachment;

/// <summary>
///     A single image or animated GIF attached to a post.
/// </summary>
public sealed record ImagePostAttachment(YouTubePostImage Image) : YouTubePostAttachment;

/// <summary>
///     A gallery of multiple images attached to a post.
/// </summary>
public sealed record MultiImagePostAttachment(EquatableArray<YouTubePostImage> Images) : YouTubePostAttachment;

/// <summary>
///     Represents a single choice in a YouTube text or image poll.
/// </summary>
public sealed record YouTubePollChoice(
    int Index,
    string Text,
    string? ImageUrl,
    bool IsSelected,
    double? VoteRatio,
    string? VotePercentage,
    bool CanSelect = false,
    bool CanDeselect = false);

/// <summary>
///     A text or image poll attached to a post.
/// </summary>
public sealed record PollPostAttachment(
    bool IsImagePoll,
    long? TotalVotes,
    string? TotalVotesText,
    EquatableArray<YouTubePollChoice> Choices) : YouTubePostAttachment
{
    public bool CanVote
    {
        get
        {
            foreach (var choice in Choices.AsSpan())
                if (choice.CanSelect || choice.CanDeselect)
                    return true;
            return false;
        }
    }

    public YouTubePollChoice? SelectedChoice
    {
        get
        {
            foreach (var choice in Choices.AsSpan())
                if (choice.IsSelected)
                    return choice;
            return null;
        }
    }

    public bool HasVisibleResults
    {
        get
        {
            if (SelectedChoice is not null)
                return true;

            foreach (var choice in Choices.AsSpan())
                if (choice.VoteRatio is not null || !string.IsNullOrWhiteSpace(choice.VotePercentage))
                    return true;
            return false;
        }
    }
}

/// <summary>
///     Represents a single choice in a YouTube trivia quiz.
/// </summary>
public sealed record YouTubeQuizChoice(
    int Index,
    string Text,
    bool? IsCorrect,
    string? Explanation,
    bool IsSelected,
    double? VoteRatio,
    string? VotePercentage,
    bool CanSelect = false);

/// <summary>
///     A trivia quiz attached to a post.
/// </summary>
public sealed record QuizPostAttachment(
    long? TotalVotes,
    string? TotalVotesText,
    EquatableArray<YouTubeQuizChoice> Choices) : YouTubePostAttachment
{
    public bool CanVote
    {
        get
        {
            foreach (var choice in Choices.AsSpan())
                if (choice.CanSelect)
                    return true;
            return false;
        }
    }

    public YouTubeQuizChoice? SelectedChoice
    {
        get
        {
            foreach (var choice in Choices.AsSpan())
                if (choice.IsSelected)
                    return choice;
            return null;
        }
    }

    public YouTubeQuizChoice? CorrectChoice
    {
        get
        {
            foreach (var choice in Choices.AsSpan())
                if (choice.IsCorrect == true)
                    return choice;
            return null;
        }
    }

    public bool IsAnswered
    {
        get
        {
            if (SelectedChoice is not null)
                return true;

            foreach (var choice in Choices.AsSpan())
                if (choice.IsCorrect.HasValue)
                    return true;
            return false;
        }
    }

    public string? Explanation
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SelectedChoice?.Explanation))
                return SelectedChoice.Explanation;

            if (!string.IsNullOrWhiteSpace(CorrectChoice?.Explanation))
                return CorrectChoice.Explanation;

            foreach (var choice in Choices.AsSpan())
                if (!string.IsNullOrWhiteSpace(choice.Explanation))
                    return choice.Explanation;
            return null;
        }
    }
}

/// <summary>
///     An embedded YouTube video, Short, live stream, or premiere attached to a post.
/// </summary>
public sealed record VideoPostAttachment(VideoSummary Video) : YouTubePostAttachment;

/// <summary>
///     An embedded YouTube playlist attached to a post.
/// </summary>
public sealed record PlaylistPostAttachment(
    string PlaylistId,
    string Title,
    string Url,
    string? AuthorName,
    string? AuthorUrl,
    string? ThumbnailUrl,
    int? VideoCount) : YouTubePostAttachment;

/// <summary>
///     A reposted or quote-shared original post.
/// </summary>
public sealed record SharedPostAttachment(YouTubePost OriginalPost) : YouTubePostAttachment;

/// <summary>
///     An attachment type not yet recognized.
/// </summary>
public sealed record UnknownPostAttachment(string RendererName) : YouTubePostAttachment;

/// <summary>
///     Represents a YouTube channel community post.
/// </summary>
public sealed record YouTubePost(
    string Id,
    string AuthorName,
    string? AuthorChannelId,
    string? AuthorHandle,
    string? AuthorUrl,
    string? AuthorAvatarUrl,
    bool AuthorIsVerified,
    string Url,
    string Text,
    string PublishedText,
    DateTimeOffset? PublishedAt,
    long? LikeCount,
    long? CommentCount,
    bool IsEdited,
    bool IsMembersOnly,
    YouTubePostAttachment? Attachment,
    bool IsLiked = false,
    bool IsDisliked = false,
    bool CanLike = false,
    bool CanDislike = false,
    EquatableArray<YouTubePostTextRun> TextRuns = default)
{
    public bool HasNavigableAuthor => VideoChannel.IsNavigableUrl(AuthorUrl);
}
