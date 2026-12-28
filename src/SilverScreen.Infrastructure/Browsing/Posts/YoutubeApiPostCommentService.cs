using Serilog;
using SilverScreen.Infrastructure.Player.Comments;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;
using YoutubeAPI.Models.Comments;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.ValueTypes;

namespace SilverScreen.Infrastructure.Browsing.Posts;

/// <summary>
///     Loads and mutates comment threads for a YouTube community post while conforming to
///     <see cref="Core.Player.Comments.IYouTubeCommentService" /> so the full comments UI works identically on posts.
/// </summary>
public sealed class YoutubeApiPostCommentService(IYouTubeClientProvider clientProvider)
    : YoutubeApiCommentServiceBase<PostId, PostCommentThreadsContinuation>(clientProvider)
{
    private static readonly ILogger LogInstance = Log.ForContext<YoutubeApiPostCommentService>();

    protected override ILogger Logger => LogInstance;
    protected override string TargetKind => "post";
    protected override string EmptyCommentsMessage => "No comments yet on this post.";
    protected override string UnavailableMessage => "Comments are turned off for this post.";
    protected override string DisabledMessage => "Comments are turned off for this post.";

    protected override bool TryParseTargetId(string value, out PostId targetId, out string canonicalId)
    {
        if (PostId.TryParse(value, out targetId))
        {
            canonicalId = targetId.Value;
            return true;
        }

        canonicalId = string.Empty;
        return false;
    }

    protected override PostId ParseTargetId(string canonicalId)
    {
        return PostId.Parse(canonicalId);
    }

    protected override Task<Page<CommentThread, PostCommentThreadsContinuation>> GetThreadsPageAsync(
        YouTubeClient client, PostId targetId, CommentSort sort, PostCommentThreadsContinuation? continuation,
        CancellationToken cancellationToken)
    {
        return continuation is null
            ? client.Posts.GetCommentsPageAsync(targetId, sort, cancellationToken)
            : client.Posts.GetCommentsPageAsync(continuation, cancellationToken);
    }

    protected override Task<Page<Comment, CommentRepliesContinuation>> GetRepliesPageAsync(
        YouTubeClient client, CommentRepliesContinuation continuation, CancellationToken cancellationToken)
    {
        return client.Posts.GetCommentRepliesPageAsync(continuation, cancellationToken);
    }

    protected override Task<Comment> CreateTopLevelCommentAsync(
        YouTubeClient client, PostId targetId, string text, CancellationToken cancellationToken)
    {
        return client.Posts.CreateCommentAsync(targetId, text, cancellationToken);
    }
}