using Serilog;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Comments;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.ValueTypes;

namespace SilverScreen.Infrastructure.Player.Comments;

/// <summary>
///     Shared YoutubeAPI comment-thread loader and mutator used by both video comments and community post comments.
/// </summary>
public abstract class YoutubeApiCommentServiceBase<TTargetId, TThreadContinuation>(
    IYouTubeClientProvider clientProvider)
    : IYouTubeCommentService, IDisposable
    where TThreadContinuation : class
{
    private readonly Dictionary<string, Comment> _apiComments = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, YouTubeComment> _mappedComments = new(StringComparer.Ordinal);

    private readonly Dictionary<string, CommentRepliesContinuation> _replyContinuationsByParentId =
        new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private bool _disposed;
    private YouTubeCommentSort _sort;
    private string? _targetId;
    private TThreadContinuation? _threadContinuation;

    private IYouTubeClientProvider ClientProvider { get; } =
        clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));

    protected abstract ILogger Logger { get; }
    protected abstract string TargetKind { get; }
    protected abstract string EmptyCommentsMessage { get; }
    protected abstract string UnavailableMessage { get; }
    protected abstract string DisabledMessage { get; }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Clear();
        _requestGate.Dispose();
        GC.SuppressFinalize(this);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _targetId = null;
            _threadContinuation = null;
            _replyContinuationsByParentId.Clear();
            _mappedComments.Clear();
            _apiComments.Clear();
        }
    }

    public Task<YouTubeCommentsResult> LoadFirstPageAsync(
        string targetId,
        YouTubeCommentSort sort,
        int count = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseTargetId(targetId, out var parsedId, out var canonicalId) || count < 1)
            return Task.FromResult(Failure($"Comments are unavailable for this {TargetKind}."));

        return ExecuteSerializedAsync(() =>
        {
            lock (_gate)
            {
                _targetId = canonicalId;
                _sort = sort;
                _threadContinuation = null;
                _replyContinuationsByParentId.Clear();
                _mappedComments.Clear();
                _apiComments.Clear();
            }

            return FetchThreadPageAsync(parsedId, sort, null, cancellationToken);
        }, cancellationToken);
    }

    public Task<YouTubeCommentsResult> LoadNextPageAsync(
        int count = 20,
        CancellationToken cancellationToken = default)
    {
        if (count < 1)
            return Task.FromResult(Failure($"Comments are unavailable for this {TargetKind}."));

        return ExecuteSerializedAsync(() =>
        {
            string? targetId;
            YouTubeCommentSort sort;
            TThreadContinuation? threadContinuation;
            lock (_gate)
            {
                targetId = _targetId;
                sort = _sort;
                threadContinuation = _threadContinuation;
            }

            if (targetId is null)
                return Task.FromResult(Failure($"Comments are unavailable for this {TargetKind}."));
            if (threadContinuation is null)
                return Task.FromResult(new YouTubeCommentsResult(
                    [], true, $"No additional comments are available for this {TargetKind}."));

            return FetchThreadPageAsync(ParseTargetId(targetId), sort, threadContinuation, cancellationToken);
        }, cancellationToken);
    }

    public Task<YouTubeCommentsResult> LoadRepliesAsync(
        string parentCommentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parentCommentId))
            return Task.FromResult(Failure("Could not load replies."));

        return ExecuteSerializedAsync(() =>
        {
            string? targetId;
            CommentRepliesContinuation? replyContinuation;
            YouTubeComment? parent = null;
            bool hasMore;
            lock (_gate)
            {
                targetId = _targetId;
                _replyContinuationsByParentId.TryGetValue(parentCommentId, out replyContinuation);
                if (replyContinuation is null && _mappedComments.TryGetValue(parentCommentId, out parent))
                {
                    parent = parent with { HasMoreReplies = false };
                    _mappedComments[parentCommentId] = parent;
                }

                hasMore = _threadContinuation is not null;
            }

            if (targetId is null)
                return Task.FromResult(Failure($"Comments are unavailable for this {TargetKind}."));
            if (replyContinuation is null)
                return Task.FromResult(new YouTubeCommentsResult(
                    parent is not null ? [parent] : [], true, "No additional replies are available.", hasMore));

            return FetchReplyPageAsync(parentCommentId, replyContinuation, cancellationToken);
        }, cancellationToken);
    }

    public async Task<YouTubeCommentTranslationResult> TranslateCommentAsync(
        string commentId,
        string text,
        string? targetLanguage = null,
        CancellationToken cancellationToken = default)
    {
        if (!CommentId.TryParse(commentId, out var parsedCommentId) || string.IsNullOrWhiteSpace(text))
            return new YouTubeCommentTranslationResult(false, ErrorMessage: "Comment could not be translated.");

        try
        {
            Comment? cachedComment;
            lock (_gate)
            {
                _apiComments.TryGetValue(commentId, out cachedComment);
            }

            var commentsClient = ClientProvider.GetClient().Videos.Comments;
            var translated = cachedComment is not null
                ? await commentsClient.TranslateAsync(cachedComment, targetLanguage, cancellationToken)
                    .ConfigureAwait(false)
                : await commentsClient.TranslateAsync(parsedCommentId, text, targetLanguage, cancellationToken)
                    .ConfigureAwait(false);
            return new YouTubeCommentTranslationResult(true, translated);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to translate {TargetKind} comment {CommentId}", TargetKind, commentId);
            return new YouTubeCommentTranslationResult(false, ErrorMessage: "Could not translate comment.");
        }
    }

    public async Task<bool> SetCommentLikeAsync(
        string commentId,
        bool like,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(commentId) || !TryGetApiComment(commentId, out var comment) || !comment.CanLike)
            return false;

        try
        {
            if (like)
                await comment.LikeAsync(cancellationToken).ConfigureAwait(false);
            else
                await comment.UnlikeAsync(cancellationToken).ConfigureAwait(false);

            lock (_gate)
            {
                if (_apiComments.TryGetValue(commentId, out var cached) && ReferenceEquals(cached, comment))
                {
                    var likeCount = comment.LikeCount.GetValueOrDefault();
                    if (comment.IsLiked != like)
                        likeCount = Math.Max(0, likeCount + (like ? 1 : -1));
                    _apiComments[commentId] = comment with { IsLiked = like, LikeCount = likeCount };
                }

                if (_mappedComments.TryGetValue(commentId, out var mapped) && mapped.IsLiked != like)
                    _mappedComments[commentId] = mapped with
                    {
                        IsLiked = like,
                        LikeCount = Math.Max(0, mapped.LikeCount + (like ? 1 : -1))
                    };
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to {Action} {TargetKind} comment {CommentId}",
                like ? "like" : "unlike", TargetKind, commentId);
            return false;
        }
    }

    public Task<YouTubeCommentPostResult> PostCommentAsync(
        string targetId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseTargetId(targetId, out var parsedId, out var canonicalId) || string.IsNullOrWhiteSpace(text))
            return Task.FromResult(new YouTubeCommentPostResult(false, ErrorMessage: "Could not post comment."));

        var trimmedText = text.Trim();
        return ExecuteMutationAsync(
            async () =>
            {
                var created = await CreateTopLevelCommentAsync(ClientProvider.GetClient(), parsedId, trimmedText,
                        cancellationToken)
                    .ConfigureAwait(false);
                var mapped = MapComment(created, null);
                lock (_gate)
                {
                    _apiComments[mapped.Id] = created;
                    if (string.Equals(_targetId, canonicalId, StringComparison.Ordinal))
                        _mappedComments[mapped.Id] = mapped;
                }

                return new YouTubeCommentPostResult(true, mapped);
            },
            "post",
            targetId,
            static err => new YouTubeCommentPostResult(false, ErrorMessage: err),
            cancellationToken);
    }

    public Task<YouTubeCommentPostResult> PostReplyAsync(
        string parentCommentId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parentCommentId) || string.IsNullOrWhiteSpace(text))
            return Task.FromResult(new YouTubeCommentPostResult(false, ErrorMessage: "Could not post reply."));

        var trimmedText = text.Trim();
        return ExecuteMutationAsync(
            async () =>
            {
                if (!TryGetApiComment(parentCommentId, out var parentComment))
                    return new YouTubeCommentPostResult(false, ErrorMessage: "Could not post reply.");

                var created = await ClientProvider.GetClient().Videos.Comments
                    .ReplyAsync(parentComment, trimmedText, cancellationToken)
                    .ConfigureAwait(false);
                var mapped = MapComment(created, parentCommentId);
                lock (_gate)
                {
                    _apiComments[mapped.Id] = created;
                    _mappedComments[mapped.Id] = mapped;
                    if (_mappedComments.TryGetValue(parentCommentId, out var parent))
                        _mappedComments[parentCommentId] = parent with { ReplyCount = parent.ReplyCount + 1 };
                }

                return new YouTubeCommentPostResult(true, mapped);
            },
            "reply to",
            parentCommentId,
            static err => new YouTubeCommentPostResult(false, ErrorMessage: err),
            cancellationToken);
    }

    public Task<YouTubeCommentPostResult> UpdateCommentAsync(
        string commentId,
        string text,
        CancellationToken cancellationToken = default)
    {
        var trimmedText = text.Trim();
        return ExecuteMutationAsync(
            async () =>
            {
                if (!TryGetApiComment(commentId, out var existingComment))
                    return new YouTubeCommentPostResult(false, ErrorMessage: "Could not update comment.");

                var updated = await ClientProvider.GetClient().Videos.Comments
                    .EditAsync(existingComment, trimmedText, cancellationToken)
                    .ConfigureAwait(false);

                var mapped = MapComment(updated, null) with { IsEdited = true };
                lock (_gate)
                {
                    _apiComments[commentId] = updated;
                    if (_mappedComments.TryGetValue(commentId, out var existing))
                        mapped = mapped with
                        {
                            Id = existing.Id,
                            ParentId = existing.ParentId,
                            ReplyCount = existing.ReplyCount,
                            HasMoreReplies = existing.HasMoreReplies,
                            IsEdited = true
                        };
                    _mappedComments[commentId] = mapped;
                }

                return new YouTubeCommentPostResult(true, mapped);
            },
            "update",
            commentId,
            static err => new YouTubeCommentPostResult(false, ErrorMessage: err),
            cancellationToken);
    }

    public Task<YouTubeCommentActionResult> DeleteCommentAsync(
        string commentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(commentId))
            return Task.FromResult(new YouTubeCommentActionResult(false, "Could not delete comment."));

        return ExecuteMutationAsync(
            async () =>
            {
                if (!TryGetApiComment(commentId, out var existingComment))
                    return new YouTubeCommentActionResult(false, "Could not delete comment.");

                await ClientProvider.GetClient().Videos.Comments
                    .DeleteAsync(existingComment, cancellationToken)
                    .ConfigureAwait(false);

                lock (_gate)
                {
                    if (_mappedComments.Remove(commentId, out var removed) &&
                        removed.ParentId is not null &&
                        _mappedComments.TryGetValue(removed.ParentId, out var parent))
                        _mappedComments[removed.ParentId] = parent with
                        {
                            ReplyCount = Math.Max(0, parent.ReplyCount - 1)
                        };

                    _apiComments.Remove(commentId);
                    _replyContinuationsByParentId.Remove(commentId);
                }

                return new YouTubeCommentActionResult(true);
            },
            "delete",
            commentId,
            static err => new YouTubeCommentActionResult(false, err),
            cancellationToken);
    }

    protected abstract bool TryParseTargetId(string value, out TTargetId targetId, out string canonicalId);
    protected abstract TTargetId ParseTargetId(string canonicalId);

    protected abstract Task<Page<CommentThread, TThreadContinuation>> GetThreadsPageAsync(
        YouTubeClient client,
        TTargetId targetId,
        CommentSort sort,
        TThreadContinuation? continuation,
        CancellationToken cancellationToken);

    protected abstract Task<Page<Comment, CommentRepliesContinuation>> GetRepliesPageAsync(
        YouTubeClient client,
        CommentRepliesContinuation continuation,
        CancellationToken cancellationToken);

    protected abstract Task<Comment> CreateTopLevelCommentAsync(
        YouTubeClient client,
        TTargetId targetId,
        string text,
        CancellationToken cancellationToken);

    private async Task<TResult> ExecuteSerializedAsync<TResult>(
        Func<Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private Task<TResult> ExecuteMutationAsync<TResult>(
        Func<Task<TResult>> action,
        string verb,
        string targetId,
        Func<string, TResult> onError,
        CancellationToken cancellationToken)
    {
        return ExecuteSerializedAsync(async () =>
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return onError(MapMutationError(exception, verb, targetId));
            }
        }, cancellationToken);
    }

    private bool TryGetApiComment(string commentId, out Comment comment)
    {
        lock (_gate)
        {
            return _apiComments.TryGetValue(commentId, out comment!);
        }
    }

    private async Task<YouTubeCommentsResult> FetchThreadPageAsync(
        TTargetId targetId,
        YouTubeCommentSort sort,
        TThreadContinuation? continuation,
        CancellationToken cancellationToken)
    {
        try
        {
            var apiSort = sort switch
            {
                YouTubeCommentSort.Top => CommentSort.Top,
                YouTubeCommentSort.Newest => CommentSort.Newest,
                _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, null)
            };
            var page = await GetThreadsPageAsync(ClientProvider.GetClient(), targetId, apiSort, continuation,
                    cancellationToken)
                .ConfigureAwait(false);

            var batch = new List<YouTubeComment>(page.Items.Count);
            bool hasMore;
            bool isEmpty;
            lock (_gate)
            {
                foreach (var thread in page.Items)
                {
                    var parentId = thread.TopLevelComment.Id.Value;
                    AddCommentTree(thread.TopLevelComment, null, batch, thread.ReplyCount, thread.NextReplies);
                    foreach (var reply in thread.Replies)
                        AddCommentTree(reply, parentId, batch);
                }

                _threadContinuation = page.Next;
                hasMore = _threadContinuation is not null;
                isEmpty = _mappedComments.Count == 0;
            }

            return new YouTubeCommentsResult(batch, true, isEmpty ? EmptyCommentsMessage : "Comments loaded.", hasMore);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CommentsUnavailableException exception)
        {
            Logger.Warning(exception, "YoutubeAPI reports comments unavailable for {TargetKind}", TargetKind);
            return Failure(UnavailableMessage);
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to fetch {TargetKind} comment threads", TargetKind);
            return Failure("Could not load comments.");
        }
    }

    private async Task<YouTubeCommentsResult> FetchReplyPageAsync(
        string parentId,
        CommentRepliesContinuation continuation,
        CancellationToken cancellationToken)
    {
        try
        {
            var page = await GetRepliesPageAsync(ClientProvider.GetClient(), continuation, cancellationToken)
                .ConfigureAwait(false);

            var batch = new List<YouTubeComment>(page.Items.Count + 1);
            bool hasMore;
            lock (_gate)
            {
                if (page.Next is not null)
                    _replyContinuationsByParentId[parentId] = page.Next;
                else
                    _replyContinuationsByParentId.Remove(parentId);

                if (_mappedComments.TryGetValue(parentId, out var parent))
                {
                    parent = parent with { HasMoreReplies = page.Next is not null };
                    _mappedComments[parentId] = parent;
                    batch.Add(parent);
                }

                foreach (var reply in page.Items)
                    AddCommentTree(reply, parentId, batch);

                hasMore = _threadContinuation is not null;
            }

            return new YouTubeCommentsResult(batch, true, "Replies loaded.", hasMore);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to fetch {TargetKind} comment replies", TargetKind);
            return Failure("Could not load replies.");
        }
    }

    private string MapMutationError(Exception exception, string verb, string targetId)
    {
        return exception switch
        {
            AuthenticationRequiredException => $"Sign in to YouTube to {verb} a comment.",
            AuthenticationExpiredException => $"Your YouTube session expired. Sign in again to {verb} comments.",
            CommentsUnavailableException => DisabledMessage,
            RateLimitedException => "You are making requests too quickly. Try again shortly.",
            _ => LogAndFallback(exception, verb, targetId)
        };
    }

    private string LogAndFallback(Exception exception, string verb, string targetId)
    {
        Logger.Warning(exception, "Failed to {Verb} {TargetKind} comment {TargetId}", verb, TargetKind, targetId);
        return $"Could not {verb} comment. Try again shortly.";
    }

    private void AddCommentTree(
        Comment comment,
        string? parentId,
        List<YouTubeComment> batch,
        int? explicitReplyCount = null,
        CommentRepliesContinuation? explicitNextReplies = null)
    {
        var nextReplies = explicitNextReplies ?? comment.NextReplies;
        var replyCount = Math.Max(
            explicitReplyCount ?? comment.ReplyCount ?? comment.Replies.Count,
            comment.Replies.Count);
        var mapped = MapComment(comment, parentId, replyCount, nextReplies is not null);
        _apiComments[mapped.Id] = comment;
        if (_mappedComments.TryAdd(mapped.Id, mapped))
            batch.Add(mapped);

        if (nextReplies is not null)
            _replyContinuationsByParentId[mapped.Id] = nextReplies;

        foreach (var nestedReply in comment.Replies)
            AddCommentTree(nestedReply, mapped.Id, batch);
    }

    private static YouTubeComment MapComment(
        Comment comment,
        string? parentId,
        int replyCount = 0,
        bool hasMoreReplies = false)
    {
        var authorName = string.IsNullOrWhiteSpace(comment.Author.Name) ? "YouTube user" : comment.Author.Name;
        return new YouTubeComment(
            comment.Id.Value,
            authorName,
            comment.Text,
            comment.PublishedText,
            Math.Max(comment.LikeCount.GetValueOrDefault(), 0),
            parentId,
            replyCount,
            hasMoreReplies,
            comment.Author.Avatar?.Url.ToString(),
            comment.IsLiked,
            comment.CanLike,
            comment.CanEdit,
            comment.CanDelete,
            comment.CanReply,
            comment.IsEdited,
            comment.CanTranslate)
        {
            GifUrl = comment.Gif?.Url.AbsoluteUri
        };
    }

    private static YouTubeCommentsResult Failure(string statusMessage)
    {
        return new YouTubeCommentsResult([], false, statusMessage);
    }
}

/// <summary>Loads video comment-thread pages and retains YoutubeAPI continuation state between requests.</summary>
public sealed class YoutubeApiCommentService(IYouTubeClientProvider clientProvider)
    : YoutubeApiCommentServiceBase<VideoId, CommentThreadsContinuation>(clientProvider)
{
    private static readonly ILogger LogInstance = Log.ForContext<YoutubeApiCommentService>();

    protected override ILogger Logger => LogInstance;
    protected override string TargetKind => "video";
    protected override string EmptyCommentsMessage => "No comments were returned for this video.";
    protected override string UnavailableMessage => "Comments are unavailable for this video.";
    protected override string DisabledMessage => "Comments are disabled for this video.";

    protected override bool TryParseTargetId(string value, out VideoId targetId, out string canonicalId)
    {
        if (VideoId.TryParse(value, out targetId))
        {
            canonicalId = targetId.Value;
            return true;
        }

        canonicalId = string.Empty;
        return false;
    }

    protected override VideoId ParseTargetId(string canonicalId)
    {
        return VideoId.Parse(canonicalId);
    }

    protected override Task<Page<CommentThread, CommentThreadsContinuation>> GetThreadsPageAsync(
        YouTubeClient client, VideoId targetId, CommentSort sort, CommentThreadsContinuation? continuation,
        CancellationToken cancellationToken)
    {
        return continuation is null
            ? client.Videos.Comments.GetThreadsPageAsync(targetId, sort, cancellationToken)
            : client.Videos.Comments.GetThreadsPageAsync(continuation, cancellationToken);
    }

    protected override Task<Page<Comment, CommentRepliesContinuation>> GetRepliesPageAsync(
        YouTubeClient client, CommentRepliesContinuation continuation, CancellationToken cancellationToken)
    {
        return client.Videos.Comments.GetRepliesPageAsync(continuation, cancellationToken);
    }

    protected override Task<Comment> CreateTopLevelCommentAsync(
        YouTubeClient client, VideoId targetId, string text, CancellationToken cancellationToken)
    {
        return client.Videos.Comments.CreateAsync(targetId, text, cancellationToken);
    }
}