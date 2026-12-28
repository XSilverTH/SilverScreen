using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.ValueTypes;
using ApiPollAttachment = YoutubeAPI.Models.Posts.PollPostAttachment;
using ApiPost = YoutubeAPI.Models.Posts.Post;
using ApiQuizAttachment = YoutubeAPI.Models.Posts.QuizPostAttachment;

namespace SilverScreen.Infrastructure.Browsing.Posts;

/// <summary>
///     Loads YouTube channel community posts, standalone post details, and executes authenticated post
///     interactions (likes, dislikes, poll votes, and quiz answers) via YoutubeAPI.
/// </summary>
public sealed class YoutubeApiPostService(
    IYouTubeClientProvider clientProvider,
    ISessionService? sessionService = null,
    TimeProvider? timeProvider = null) : IPostService
{
    private const int MaxCachedPosts = 128;
    private static readonly TimeSpan PostCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiPostService>();

    private readonly BoundedLruCache<string, CachedApiPost> _apiPostCache =
        new(MaxCachedPosts, StringComparer.Ordinal, timeProvider);

    private readonly IYouTubeClientProvider _clientProvider =
        clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));

    public event EventHandler<YouTubePost>? PostUpdated;

    public async Task<YouTubePostsPage> GetChannelPostsAsync(
        string channelUrl,
        string? continuationToken = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = _clientProvider.GetClient();
            Page<ApiPost, ChannelPostsContinuation> page;
            if (string.IsNullOrWhiteSpace(continuationToken))
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(channelUrl);
                page = await client.Channels.GetPostsPageAsync(ChannelReference.Parse(channelUrl), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                page = await client.Channels
                    .GetPostsPageAsync(ChannelPostsContinuation.Import(continuationToken), cancellationToken)
                    .ConfigureAwait(false);
            }

            var mapped = new List<YouTubePost>(page.Items.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var apiPost in page.Items)
            {
                if (!seenIds.Add(apiPost.Id.Value))
                    continue;

                CacheApiPost(client, apiPost);
                mapped.Add(YoutubeApiPostMapper.Map(apiPost));
            }

            return new YouTubePostsPage(
                mapped,
                page.Next?.Export(),
                true,
                mapped.Count == 0 ? "This channel hasn't published any posts yet." : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            Logger.Warning(exception, "Invalid channel or continuation reference when loading posts");
            return YouTubePostsPage.Failed("Could not load channel posts.");
        }
        catch (ResourceNotFoundException exception)
        {
            Logger.Warning(exception, "Channel posts tab was not found");
            return new YouTubePostsPage([], null, true, "This channel doesn't have a Posts tab.");
        }
        catch (RateLimitedException exception)
        {
            Logger.Warning(exception, "YouTube rate limited channel posts request");
            return YouTubePostsPage.Failed("YouTube is rate limiting requests. Try again shortly.");
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed while loading channel posts");
            return YouTubePostsPage.Failed("Could not load channel posts. Try again in a moment.");
        }
    }

    public async Task<YouTubePostResult> GetPostAsync(
        string postIdOrUrl,
        CancellationToken cancellationToken = default)
    {
        if (!PostId.TryParse(postIdOrUrl, out var parsedPostId))
            return YouTubePostResult.Failed("Invalid YouTube post link or identifier.");

        try
        {
            var client = _clientProvider.GetClient();
            var apiPost = await client.Posts.GetAsync(parsedPostId, cancellationToken).ConfigureAwait(false);
            CacheApiPost(client, apiPost);
            var mapped = YoutubeApiPostMapper.Map(apiPost);
            PostUpdated?.Invoke(this, mapped);
            return new YouTubePostResult(mapped, true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceNotFoundException exception)
        {
            Logger.Warning(exception, "Requested YouTube post was not found");
            return YouTubePostResult.Failed("This post could not be found.");
        }
        catch (ResourceUnavailableException exception)
        {
            Logger.Warning(exception, "Requested YouTube post is unavailable");
            return YouTubePostResult.Failed(string.IsNullOrWhiteSpace(exception.Message)
                ? "This post is unavailable."
                : exception.Message);
        }
        catch (RateLimitedException exception)
        {
            Logger.Warning(exception, "YouTube rate limited post detail request");
            return YouTubePostResult.Failed("YouTube is rate limiting requests. Try again shortly.");
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed while loading post details");
            return YouTubePostResult.Failed("Could not load this post. Try again in a moment.");
        }
    }

    public Task<YouTubePostActionResult> SetLikeAsync(
        string postId, bool like, CancellationToken cancellationToken = default)
    {
        return SetReactionAsync(postId, true, like, cancellationToken);
    }

    public Task<YouTubePostActionResult> SetDislikeAsync(
        string postId, bool dislike, CancellationToken cancellationToken = default)
    {
        return SetReactionAsync(postId, false, dislike, cancellationToken);
    }

    public Task<YouTubePostActionResult> VotePollAsync(
        string postId, int choiceIndex, CancellationToken cancellationToken = default)
    {
        if (choiceIndex < 0)
            return Task.FromResult(new YouTubePostActionResult(false, ErrorMessage: "Could not submit poll vote."));

        return ExecutePostInteractionAsync(
            postId,
            "Sign in to vote in polls.",
            "Could not submit poll vote.",
            "vote in this poll",
            async (client, parsedPostId, cached, ct) =>
            {
                if (cached?.Attachment is ApiPollAttachment poll &&
                    (uint)choiceIndex < (uint)poll.Choices.Count &&
                    poll.Choices[choiceIndex].CanSelect)
                    await client.Posts.VoteAsync(poll.Choices[choiceIndex], ct).ConfigureAwait(false);
                else
                    await client.Posts.VoteAsync(parsedPostId, choiceIndex, ct).ConfigureAwait(false);

                return await TryRefreshPostAsync(client, parsedPostId, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<YouTubePostActionResult> UnvotePollAsync(
        string postId, CancellationToken cancellationToken = default)
    {
        return ExecutePostInteractionAsync(
            postId,
            "Sign in to vote in polls.",
            "Could not remove poll vote.",
            "update your vote",
            async (client, parsedPostId, cached, ct) =>
            {
                if (cached?.Attachment is ApiPollAttachment poll &&
                    (poll.SelectedChoice is { CanDeselect: true } selected ||
                     (selected = poll.Choices.FirstOrDefault(static c => c.CanDeselect)) is not null))
                    await client.Posts.UnvoteAsync(selected, ct).ConfigureAwait(false);
                else
                    await client.Posts.UnvoteAsync(parsedPostId, ct).ConfigureAwait(false);

                return await TryRefreshPostAsync(client, parsedPostId, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<YouTubePostActionResult> AnswerQuizAsync(
        string postId, int choiceIndex, CancellationToken cancellationToken = default)
    {
        if (choiceIndex < 0)
            return Task.FromResult(new YouTubePostActionResult(false, ErrorMessage: "Could not submit quiz answer."));

        return ExecutePostInteractionAsync(
            postId,
            "Sign in to answer quizzes.",
            "Could not submit quiz answer.",
            "answer this quiz",
            async (client, parsedPostId, cached, ct) =>
            {
                if (cached?.Attachment is ApiQuizAttachment quiz &&
                    (uint)choiceIndex < (uint)quiz.Choices.Count &&
                    quiz.Choices[choiceIndex].CanSelect)
                    await client.Posts.AnswerQuizAsync(quiz.Choices[choiceIndex], ct).ConfigureAwait(false);
                else
                    await client.Posts.AnswerQuizAsync(parsedPostId, choiceIndex, ct).ConfigureAwait(false);

                return await TryRefreshPostAsync(client, parsedPostId, ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public IYouTubeCommentService CreatePostCommentService()
    {
        return new YoutubeApiPostCommentService(_clientProvider);
    }

    private Task<YouTubePostActionResult> SetReactionAsync(
        string postId, bool isLike, bool active, CancellationToken cancellationToken)
    {
        var verb = isLike ? "like" : "dislike";
        return ExecutePostInteractionAsync(
            postId,
            $"Sign in to {verb} posts.",
            $"Could not update post {verb}.",
            verb,
            async (client, parsedPostId, cached, ct) =>
            {
                if (cached is not null)
                {
                    await (isLike
                            ? active ? client.Posts.LikeAsync(cached, ct) : client.Posts.UnlikeAsync(cached, ct)
                            : active
                                ? client.Posts.DislikeAsync(cached, ct)
                                : client.Posts.UndislikeAsync(cached, ct))
                        .ConfigureAwait(false);

                    var updated = isLike ? ApplyLikeUpdate(cached, active) : ApplyDislikeUpdate(cached, active);
                    CacheApiPost(client, updated);
                    var mapped = YoutubeApiPostMapper.Map(updated);
                    PostUpdated?.Invoke(this, mapped);
                    return mapped;
                }

                await (isLike
                        ? active ? client.Posts.LikeAsync(parsedPostId, ct) : client.Posts.UnlikeAsync(parsedPostId, ct)
                        : active
                            ? client.Posts.DislikeAsync(parsedPostId, ct)
                            : client.Posts.UndislikeAsync(parsedPostId, ct))
                    .ConfigureAwait(false);
                return null;
            },
            cancellationToken);
    }

    private async Task<YouTubePostActionResult> ExecutePostInteractionAsync(
        string postId,
        string signedOutMessage,
        string invalidIdMessage,
        string actionDescription,
        Func<YouTubeClient, PostId, ApiPost?, CancellationToken, Task<YouTubePost?>> execute,
        CancellationToken cancellationToken)
    {
        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
            return new YouTubePostActionResult(false, ErrorMessage: signedOutMessage);

        if (!PostId.TryParse(postId, out var parsedPostId))
            return new YouTubePostActionResult(false, ErrorMessage: invalidIdMessage);

        try
        {
            var client = _clientProvider.GetAuthenticatedClient();
            var cached = GetCachedApiPost(client, parsedPostId.Value);
            var updatedPost = await execute(client, parsedPostId, cached, cancellationToken).ConfigureAwait(false);
            return new YouTubePostActionResult(true, updatedPost);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new YouTubePostActionResult(false, ErrorMessage: MapActionError(exception, actionDescription));
        }
    }

    private async Task<YouTubePost?> TryRefreshPostAsync(
        YouTubeClient client, PostId postId, CancellationToken cancellationToken)
    {
        try
        {
            var refreshed = await client.Posts.GetAsync(postId, cancellationToken).ConfigureAwait(false);
            CacheApiPost(client, refreshed);
            var mapped = YoutubeApiPostMapper.Map(refreshed);
            PostUpdated?.Invoke(this, mapped);
            return mapped;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Could not refresh post after poll/quiz interaction");
            return null;
        }
    }

    private void CacheApiPost(YouTubeClient client, ApiPost post)
    {
        _apiPostCache.Set(post.Id.Value, new CachedApiPost(client, post), PostCacheTtl);
    }

    private ApiPost? GetCachedApiPost(YouTubeClient client, string postId)
    {
        return _apiPostCache.TryGetValue(postId, out var cached) && ReferenceEquals(cached.Client, client)
            ? cached.Post
            : null;
    }

    private static ApiPost ApplyLikeUpdate(ApiPost post, bool like)
    {
        var likeCount = post.LikeCount;
        if (likeCount is { } current && post.IsLiked != like)
            likeCount = Math.Max(0, current + (like ? 1 : -1));

        return post with { IsLiked = like, IsDisliked = like ? false : post.IsDisliked, LikeCount = likeCount };
    }

    private static ApiPost ApplyDislikeUpdate(ApiPost post, bool dislike)
    {
        var likeCount = post.LikeCount;
        if (dislike && post.IsLiked && likeCount is { } current)
            likeCount = Math.Max(0, current - 1);

        return post with { IsLiked = dislike ? false : post.IsLiked, IsDisliked = dislike, LikeCount = likeCount };
    }

    private static string MapActionError(Exception exception, string actionDescription)
    {
        return exception switch
        {
            AuthenticationRequiredException => $"Sign in to YouTube to {actionDescription}.",
            AuthenticationExpiredException or PermissionDeniedException =>
                "Your YouTube session expired. Please sign in again.",
            RateLimitedException => "You are making requests too quickly. Try again shortly.",
            InvalidOperationException => LogAndReturn(exception, "Post interaction action token unavailable",
                $"Could not {actionDescription}."),
            _ => LogAndReturn(exception, "Failure during post interaction",
                $"Could not {actionDescription}. Try again shortly.")
        };
    }

    private static string LogAndReturn(Exception ex, string logMessage, string userMessage)
    {
        Logger.Warning(ex, logMessage);
        return userMessage;
    }

    private sealed record CachedApiPost(YouTubeClient Client, ApiPost Post);
}