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
    private readonly HashSet<string> _loadedCommentIds = new(StringComparer.Ordinal);
    private readonly List<YouTubeComment> _loadedComments = [];

    private readonly Dictionary<string, CommentRepliesContinuation> _replyContinuationsByParentId =
        new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private bool _disposed;
    private YouTubeCommentSort _sort;
    private string? _targetId;
    private TThreadContinuation? _threadContinuation;

    protected IYouTubeClientProvider ClientProvider { get; } =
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
    }

    public void Clear()
    {
        lock (_gate)
        {
            _targetId = null;
            _threadContinuation = null;
            _replyContinuationsByParentId.Clear();
            _loadedComments.Clear();
            _loadedCommentIds.Clear();
            _apiComments.Clear();
        }
    }

    public async Task<YouTubeCommentsResult> LoadFirstPageAsync(
        string targetId,
        YouTubeCommentSort sort,
        int count = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseTargetId(targetId, out var parsedId, out var canonicalId) || count < 1)
            return Failure($"Comments are unavailable for this {TargetKind}.");

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Reset(canonicalId, sort);
            return await FetchThreadPageAsync(parsedId, sort, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public async Task<YouTubeCommentsResult> LoadNextPageAsync(
        int count = 20,
        CancellationToken cancellationToken = default)
    {
        if (count < 1)
            return Failure($"Comments are unavailable for this {TargetKind}.");

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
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
                return Failure($"Comments are unavailable for this {TargetKind}.");
            if (threadContinuation is null)
                return Snapshot($"No additional comments are available for this {TargetKind}.", false);

            return await FetchThreadPageAsync(ParseTargetId(targetId), sort, threadContinuation, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public async Task<YouTubeCommentsResult> LoadRepliesAsync(
        string parentCommentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parentCommentId))
            return Failure("Could not load replies.");

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? targetId;
            CommentRepliesContinuation? replyContinuation;
            lock (_gate)
            {
                targetId = _targetId;
                _replyContinuationsByParentId.TryGetValue(parentCommentId, out replyContinuation);
            }

            if (targetId is null)
                return Failure($"Comments are unavailable for this {TargetKind}.");
            if (replyContinuation is null)
                return Snapshot("No additional replies are available.", HasMore());

            return await FetchReplyPageAsync(parentCommentId, replyContinuation, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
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
        if (string.IsNullOrWhiteSpace(commentId))
            return false;

        try
        {
            Comment comment;
            lock (_gate)
            {
                if (!_apiComments.TryGetValue(commentId, out comment!))
                    return false;
            }

            if (!comment.CanLike)
                return false;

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

                UpdateLoadedLikeState(commentId, like);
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

    public async Task<YouTubeCommentPostResult> PostCommentAsync(
        string targetId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseTargetId(targetId, out var parsedId, out var canonicalId) || string.IsNullOrWhiteSpace(text))
            return new YouTubeCommentPostResult(false, ErrorMessage: "Could not post comment.");

        var trimmedText = text.Trim();
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var created = await CreateTopLevelCommentAsync(ClientProvider.GetClient(), parsedId, trimmedText,
                    cancellationToken)
                .ConfigureAwait(false);

            var mapped = MapComment(created, null);
            lock (_gate)
            {
                _apiComments[mapped.Id] = created;
                if (string.Equals(_targetId, canonicalId, StringComparison.Ordinal) &&
                    _loadedCommentIds.Add(mapped.Id))
                    _loadedComments.Insert(0, mapped);
            }

            return new YouTubeCommentPostResult(true, mapped);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new YouTubeCommentPostResult(false, ErrorMessage: MapMutationError(exception, "post", targetId));
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public async Task<YouTubeCommentPostResult> PostReplyAsync(
        string parentCommentId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parentCommentId) || string.IsNullOrWhiteSpace(text))
            return new YouTubeCommentPostResult(false, ErrorMessage: "Could not post reply.");

        var trimmedText = text.Trim();
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Comment parentComment;
            lock (_gate)
            {
                if (!_apiComments.TryGetValue(parentCommentId, out parentComment!))
                    return new YouTubeCommentPostResult(false, ErrorMessage: "Could not post reply.");
            }

            var created = await ClientProvider.GetClient().Videos.Comments
                .ReplyAsync(parentComment, trimmedText, cancellationToken)
                .ConfigureAwait(false);
            var mapped = MapComment(created, parentCommentId);
            lock (_gate)
            {
                _apiComments[mapped.Id] = created;
                if (_loadedCommentIds.Add(mapped.Id))
                {
                    _loadedComments.Add(mapped);
                    IncrementParentReplyCount(parentCommentId);
                }
            }

            return new YouTubeCommentPostResult(true, mapped);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new YouTubeCommentPostResult(false,
                ErrorMessage: MapMutationError(exception, "reply to", parentCommentId));
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public async Task<YouTubeCommentPostResult> UpdateCommentAsync(
        string commentId,
        string text,
        CancellationToken cancellationToken = default)
    {
        var trimmedText = text.Trim();
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Comment existingComment;
            lock (_gate)
            {
                if (!_apiComments.TryGetValue(commentId, out existingComment!))
                    return new YouTubeCommentPostResult(false, ErrorMessage: "Could not update comment.");
            }

            var updated = await ClientProvider.GetClient().Videos.Comments
                .EditAsync(existingComment, trimmedText, cancellationToken)
                .ConfigureAwait(false);

            var mapped = MapComment(updated, null) with { IsEdited = true };
            lock (_gate)
            {
                _apiComments[commentId] = updated;
                for (var i = 0; i < _loadedComments.Count; i++)
                {
                    if (!string.Equals(_loadedComments[i].Id, commentId, StringComparison.Ordinal))
                        continue;

                    var existing = _loadedComments[i];
                    _loadedComments[i] = mapped with
                    {
                        Id = existing.Id,
                        ParentId = existing.ParentId,
                        ReplyCount = existing.ReplyCount,
                        HasMoreReplies = existing.HasMoreReplies,
                        IsEdited = true
                    };
                    mapped = _loadedComments[i];
                    break;
                }
            }

            return new YouTubeCommentPostResult(true, mapped);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new YouTubeCommentPostResult(false, ErrorMessage: MapMutationError(exception, "update", commentId));
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public async Task<YouTubeCommentActionResult> DeleteCommentAsync(
        string commentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(commentId))
            return new YouTubeCommentActionResult(false, "Could not delete comment.");

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Comment existingComment;
            lock (_gate)
            {
                if (!_apiComments.TryGetValue(commentId, out existingComment!))
                    return new YouTubeCommentActionResult(false, "Could not delete comment.");
            }

            await ClientProvider.GetClient().Videos.Comments
                .DeleteAsync(existingComment, cancellationToken)
                .ConfigureAwait(false);

            lock (_gate)
            {
                var parentId = _loadedComments
                    .FirstOrDefault(item => string.Equals(item.Id, commentId, StringComparison.Ordinal))
                    ?.ParentId;

                var toRemove = new HashSet<string>(StringComparer.Ordinal) { commentId };
                var expanded = true;
                while (expanded)
                {
                    expanded = false;
                    foreach (var item in _loadedComments)
                        if (item.ParentId is not null && toRemove.Contains(item.ParentId) && toRemove.Add(item.Id))
                            expanded = true;
                }

                for (var i = _loadedComments.Count - 1; i >= 0; i--)
                {
                    var item = _loadedComments[i];
                    if (!toRemove.Contains(item.Id))
                        continue;

                    _loadedCommentIds.Remove(item.Id);
                    _apiComments.Remove(item.Id);
                    _replyContinuationsByParentId.Remove(item.Id);
                    _loadedComments.RemoveAt(i);
                }

                _apiComments.Remove(commentId);
                _replyContinuationsByParentId.Remove(commentId);

                if (parentId is not null)
                    for (var i = 0; i < _loadedComments.Count; i++)
                    {
                        if (!string.Equals(_loadedComments[i].Id, parentId, StringComparison.Ordinal))
                            continue;
                        var parent = _loadedComments[i];
                        _loadedComments[i] = parent with { ReplyCount = Math.Max(0, parent.ReplyCount - 1) };
                        break;
                    }
            }

            return new YouTubeCommentActionResult(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new YouTubeCommentActionResult(false, MapMutationError(exception, "delete", commentId));
        }
        finally
        {
            _requestGate.Release();
        }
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

            lock (_gate)
            {
                foreach (var thread in page.Items)
                {
                    var parentId = thread.TopLevelComment.Id.Value;
                    AddCommentTree(thread.TopLevelComment, null, thread.ReplyCount, thread.NextReplies);
                    foreach (var reply in thread.Replies)
                        AddCommentTree(reply, parentId);
                }

                _threadContinuation = page.Next;
            }

            return Snapshot(_loadedComments.Count == 0 ? EmptyCommentsMessage : "Comments loaded.", HasMore());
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
            lock (_gate)
            {
                foreach (var reply in page.Items)
                    AddCommentTree(reply, parentId);

                if (page.Next is not null)
                    _replyContinuationsByParentId[parentId] = page.Next;
                else
                    _replyContinuationsByParentId.Remove(parentId);

                UpdateParentReplyMetadata(parentId, page.Next is not null);
            }

            return Snapshot("Replies loaded.", HasMore());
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

    private void Reset(string targetId, YouTubeCommentSort sort)
    {
        lock (_gate)
        {
            _targetId = targetId;
            _sort = sort;
            _threadContinuation = null;
            _replyContinuationsByParentId.Clear();
            _loadedComments.Clear();
            _loadedCommentIds.Clear();
            _apiComments.Clear();
        }
    }

    private void AddCommentTree(
        Comment comment,
        string? parentId,
        int? explicitReplyCount = null,
        CommentRepliesContinuation? explicitNextReplies = null)
    {
        var nextReplies = explicitNextReplies ?? comment.NextReplies;
        var replyCount = Math.Max(
            explicitReplyCount ?? comment.ReplyCount ?? comment.Replies.Count,
            comment.Replies.Count);
        AddComment(comment, parentId, replyCount, nextReplies is not null);
        if (nextReplies is not null)
            _replyContinuationsByParentId[comment.Id.Value] = nextReplies;

        foreach (var nestedReply in comment.Replies)
            AddCommentTree(nestedReply, comment.Id.Value);
    }

    private void AddComment(Comment comment, string? parentId, int replyCount = 0, bool hasMoreReplies = false)
    {
        _apiComments[comment.Id.Value] = comment;
        if (!_loadedCommentIds.Add(comment.Id.Value))
            return;
        _loadedComments.Add(MapComment(comment, parentId, replyCount, hasMoreReplies));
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

    private void UpdateLoadedLikeState(string commentId, bool isLiked)
    {
        for (var i = 0; i < _loadedComments.Count; i++)
        {
            if (!string.Equals(_loadedComments[i].Id, commentId, StringComparison.Ordinal))
                continue;

            var item = _loadedComments[i];
            if (item.IsLiked != isLiked)
                _loadedComments[i] = item with
                {
                    IsLiked = isLiked,
                    LikeCount = Math.Max(0, item.LikeCount + (isLiked ? 1 : -1))
                };
            break;
        }
    }

    private void IncrementParentReplyCount(string parentId)
    {
        for (var i = 0; i < _loadedComments.Count; i++)
        {
            if (!string.Equals(_loadedComments[i].Id, parentId, StringComparison.Ordinal))
                continue;

            var parent = _loadedComments[i];
            _loadedComments[i] = parent with { ReplyCount = parent.ReplyCount + 1 };
            break;
        }
    }

    private void UpdateParentReplyMetadata(string parentId, bool hasMoreReplies)
    {
        var loadedRepliesCount = 0;
        var parentIndex = -1;
        for (var i = 0; i < _loadedComments.Count; i++)
        {
            var item = _loadedComments[i];
            if (string.Equals(item.Id, parentId, StringComparison.Ordinal))
                parentIndex = i;
            else if (string.Equals(item.ParentId, parentId, StringComparison.Ordinal))
                loadedRepliesCount++;
        }

        if (parentIndex < 0)
            return;

        var parent = _loadedComments[parentIndex];
        _loadedComments[parentIndex] = parent with
        {
            ReplyCount = Math.Max(parent.ReplyCount, loadedRepliesCount),
            HasMoreReplies = hasMoreReplies
        };
    }

    private bool HasMore()
    {
        lock (_gate)
        {
            return _threadContinuation is not null;
        }
    }

    private YouTubeCommentsResult Snapshot(string message, bool hasMore)
    {
        lock (_gate)
        {
            return new YouTubeCommentsResult([.. _loadedComments], true, message, hasMore);
        }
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