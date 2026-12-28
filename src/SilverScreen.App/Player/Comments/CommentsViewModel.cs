using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Player.Comments;

public enum CommentsViewStatus
{
    Unavailable,
    Loading,
    Error,
    Empty,
    List
}

public sealed record CommentRowState(
    YouTubeComment Comment,
    int ReplyCount,
    bool RepliesExpanded,
    bool CanTranslate = false,
    bool IsTranslated = false,
    bool IsTranslating = false,
    string? TranslatedText = null,
    string? TranslationError = null,
    int Depth = 0,
    bool IsLastSibling = true,
    EquatableArray<bool> AncestorHasMoreSiblings = default,
    bool HasMoreReplies = false,
    bool IsLoadingReplies = false,
    string? LoadMoreRepliesParentId = null,
    bool IsLoadingMoreReplies = false,
    bool IsFirstSibling = true,
    bool IsLastInThread = true,
    string? ThreadRootCommentId = null,
    bool CanEdit = false,
    bool CanDelete = false,
    bool IsEditing = false,
    bool IsSavingEdit = false,
    string? EditError = null,
    bool IsDeleting = false,
    string? DeleteError = null,
    bool IsTextExpanded = false,
    bool CanReply = false,
    bool IsReplying = false,
    bool IsPostingReply = false,
    string? ReplyDraft = null,
    string? ReplyError = null,
    EquatableArray<string> AncestorCommentIds = default,
    int LoadMoreRepliesRemainingCount = 0,
    string? ReplyToAuthorName = null,
    bool IsCollapsing = false);

public sealed record CommentsViewState(
    CommentsViewStatus Status,
    IReadOnlyList<CommentRowState> VisibleComments,
    string StatusMessage,
    bool IsLoadingMore = false,
    bool HasMore = false,
    string PaginationLoadingMessage = "Loading more comments…",
    bool IsPostingComment = false,
    string? PostCommentError = null,
    string? PaginationError = null);

public sealed class CommentsViewModel(
    IYouTubeCommentService comments,
    IPreferencesService? preferences = null,
    INotificationService? notifications = null) : ObservableObject, IDisposable
{
    public const int InitialPageSize = 20;
    public const int PageSizeIncrement = InitialPageSize;
    private const string DefaultErrorMessage = "Comments could not be loaded. Try again shortly.";
    private static readonly ILogger Logger = Log.ForContext<CommentsViewModel>();

    private readonly HashSet<string> _collapsingParentIds = new(StringComparer.Ordinal);
    private readonly IYouTubeCommentService _comments = comments ?? throw new ArgumentNullException(nameof(comments));
    private readonly Dictionary<string, YouTubeComment> _commentsById = [];
    private readonly Lock _loadGate = new();
    private readonly Dictionary<string, CommentNodeState> _nodeStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<YouTubeComment>> _repliesByParentId = [];
    private readonly List<string> _topLevelCommentIds = [];
    private Dictionary<string, CommentRowState> _cachedRowStates = new(StringComparer.Ordinal);
    private bool _disposed;
    private bool _hasLoadedCurrentVideo;
    private bool _hasMore;
    private bool _isPostingComment;
    private CancellationTokenSource? _loadCancellation;
    private long _loadGeneration;
    private CancellationTokenSource? _loadMoreCancellation;
    private long _loadMoreGeneration;
    private string? _paginationError;
    private string? _postCommentError;
    private YouTubeCommentSort _sort = YouTubeCommentSort.Top;
    private string? _videoId;

    public CommentsViewState State { get; private set; } = new(CommentsViewStatus.Unavailable, [], string.Empty);

    public event EventHandler<CommentsViewState>? StateChanged;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelLoad();
        StateChanged = null;
        ClearComments();
        _comments.Clear();
    }

    public void SetVideo(string? videoId) =>
        SetTarget(videoId is not null && PlaybackRequest.LooksLikeYouTubeVideoId(videoId) ? videoId : null);

    public void SetPost(string? postId) =>
        SetTarget(YouTubeUrlParser.IsValidPostId(postId) ? postId!.Trim() : null);

    private void SetTarget(string? targetId)
    {
        if (string.Equals(_videoId, targetId, StringComparison.Ordinal))
            return;

        CancelLoad();
        _videoId = targetId;
        _hasLoadedCurrentVideo = false;
        _hasMore = false;
        ClearComments();
        if (_videoId is null)
        {
            _comments.Clear();
            Publish(CommentsViewStatus.Unavailable, string.Empty);
            return;
        }

        StartLoad();
    }

    public void EnsureLoaded()
    {
        if (!_disposed && _videoId is not null && !_hasLoadedCurrentVideo && _loadCancellation is null)
            StartLoad();
    }

    public void Retry()
    {
        if (!_disposed && _videoId is not null)
            StartLoad();
    }

    public void SetSortSelection(uint selected)
    {
        _sort = selected == 1 ? YouTubeCommentSort.Newest : YouTubeCommentSort.Top;
        _hasMore = false;
        if (_videoId is not null)
            StartLoad();
    }

    public void ClearPostError()
    {
        lock (_loadGate)
        {
            if (_disposed || _postCommentError is null)
                return;

            _postCommentError = null;
            PublishVisibleState();
        }
    }

    public async Task<bool> PostCommentAsync(string text, string? authorName = null, string? authorAvatarUrl = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string videoId;
        long generation;
        var trimmedText = text.Trim();

        lock (_loadGate)
        {
            if (_disposed || _videoId is null || _isPostingComment)
                return false;

            _isPostingComment = true;
            _postCommentError = null;
            videoId = _videoId;
            generation = _loadGeneration;
            PublishVisibleState();
        }

        var (canceled, result) = await RunGuardedAsync(
            generation,
            videoId,
            () => _comments.PostCommentAsync(videoId, trimmedText),
            () => _isPostingComment = false,
            static () => new YouTubeCommentPostResult(false, ErrorMessage: "Could not post comment. Try again shortly."),
            "Failed to post comment for video {VideoId}",
            videoId).ConfigureAwait(false);
        if (canceled)
            return false;

        lock (_loadGate)
        {
            _isPostingComment = false;
            if (!IsCurrentGenerationLocked(generation, videoId))
                return false;

            if (result is { IsSuccess: true, Comment: { } posted })
            {
                var comment = ResolvePostedAuthor(posted, authorName, authorAvatarUrl, "You");
                var alreadyExists = _commentsById.ContainsKey(comment.Id);
                _commentsById[comment.Id] = comment;
                if (!alreadyExists)
                    _topLevelCommentIds.Insert(0, comment.Id);

                _postCommentError = null;
                Publish(CommentsViewStatus.List, State.StatusMessage);
                return true;
            }

            _postCommentError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Could not post comment. Try again shortly."
                : result.ErrorMessage;
            PublishVisibleState();
            return false;
        }
    }

    public void BeginReply(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) ||
                !_commentsById.TryGetValue(commentId, out var comment) ||
                !comment.CanReply || GetStateOrDefault(commentId)?.IsDeleting == true)
                return;

            var state = GetOrCreateState(commentId);
            state.IsReplying = true;
            state.ReplyError = null;
            if (state.ReplyDraft is null &&
                !string.IsNullOrWhiteSpace(comment.ParentId) &&
                !string.IsNullOrWhiteSpace(comment.AuthorName))
            {
                var mention = comment.AuthorName.StartsWith('@') ? comment.AuthorName : $"@{comment.AuthorName}";
                state.ReplyDraft = $"{mention} ";
            }

            PublishVisibleState();
        }
    }

    public void UpdateReplyDraft(string commentId, string text)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) ||
                GetStateOrDefault(commentId) is not { IsReplying: true } state)
                return;

            state.ReplyDraft = text;
            if (state.ReplyError is null)
                return;

            state.ReplyError = null;
            PublishVisibleState();
        }
    }

    public void CancelReply(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) ||
                GetStateOrDefault(commentId) is not { IsPostingReply: false } state)
                return;

            var changed = state.IsReplying || state.ReplyDraft is not null || state.ReplyError is not null;
            state.IsReplying = false;
            state.ReplyDraft = null;
            state.ReplyError = null;
            if (changed)
                PublishVisibleState();
        }
    }

    public Task<bool> PostReplyAsync(
        string commentId,
        string text,
        string? authorName = null,
        string? authorAvatarUrl = null)
    {
        if (string.IsNullOrWhiteSpace(commentId) || string.IsNullOrWhiteSpace(text))
            return Task.FromResult(false);

        var trimmedText = text.Trim();
        return RunNodeActionAsync(
            commentId,
            prepare: (target, state) =>
            {
                if (!target.CanReply || state.IsPostingReply || state.IsDeleting)
                    return false;
                state.IsPostingReply = true;
                state.ReplyError = null;
                state.ReplyDraft = trimmedText;
                return true;
            },
            executeAsync: _ => _comments.PostReplyAsync(commentId, trimmedText),
            clearBusy: static s => s.IsPostingReply = false,
            onError: static () => new YouTubeCommentPostResult(false, ErrorMessage: "Could not post reply. Try again shortly."),
            logMessage: "Failed to post reply to comment {CommentId}",
            applyResult: result =>
            {
                if (result is { IsSuccess: true, Comment: { } posted })
                {
                    var reply = ResolvePostedAuthor(posted, authorName, authorAvatarUrl, "You") with
                    {
                        ParentId = commentId
                    };

                    if (_commentsById.TryAdd(reply.Id, reply))
                    {
                        AddReplies(commentId, [reply]);
                        if (_commentsById.TryGetValue(commentId, out var parent))
                            _commentsById[commentId] = parent with { ReplyCount = parent.ReplyCount + 1 };
                    }
                    else
                    {
                        _commentsById[reply.Id] = reply;
                    }

                    var state = GetOrCreateState(commentId);
                    state.RepliesExpanded = true;
                    state.IsReplying = false;
                    state.ReplyDraft = null;
                    state.ReplyError = null;
                    Publish(CommentsViewStatus.List, State.StatusMessage);
                    return true;
                }

                GetOrCreateState(commentId).ReplyError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Could not post reply. Try again shortly."
                    : result.ErrorMessage;
                PublishVisibleState();
                return false;
            });
    }

    public void BeginEdit(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) ||
                !_commentsById.TryGetValue(commentId, out var comment) ||
                !comment.CanEdit || GetStateOrDefault(commentId)?.IsDeleting == true)
                return;

            var state = GetOrCreateState(commentId);
            state.IsEditing = true;
            state.EditError = null;
            PublishVisibleState();
        }
    }

    public void CancelEdit(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) ||
                GetStateOrDefault(commentId) is not { IsSavingEdit: false } state)
                return;

            var changed = state.IsEditing || state.EditError is not null;
            state.IsEditing = false;
            state.EditError = null;
            if (changed)
                PublishVisibleState();
        }
    }

    public Task<bool> SaveEditAsync(string commentId, string newText)
    {
        if (string.IsNullOrWhiteSpace(commentId) || string.IsNullOrWhiteSpace(newText))
            return Task.FromResult(false);

        var trimmedText = newText.Trim();
        return RunNodeActionAsync(
            commentId,
            prepare: (original, state) =>
            {
                if (!original.CanEdit || state.IsSavingEdit || state.IsDeleting)
                    return false;
                state.IsSavingEdit = true;
                state.EditError = null;
                return true;
            },
            executeAsync: _ => _comments.UpdateCommentAsync(commentId, trimmedText),
            clearBusy: static s => s.IsSavingEdit = false,
            onError: static () => new YouTubeCommentPostResult(false, ErrorMessage: "Could not update comment. Try again shortly."),
            logMessage: "Failed to update comment {CommentId}",
            applyResult: result =>
            {
                if (result is { IsSuccess: true, Comment: { } updated })
                {
                    if (_commentsById.TryGetValue(commentId, out var current))
                        _commentsById[commentId] = ResolvePostedAuthor(
                            updated, current.AuthorName, current.AuthorAvatarUrl, current.AuthorName) with
                        {
                            Id = current.Id,
                            ParentId = current.ParentId,
                            ReplyCount = current.ReplyCount,
                            HasMoreReplies = current.HasMoreReplies,
                            IsEdited = true
                        };

                    if (_nodeStates.TryGetValue(commentId, out var state))
                    {
                        state.IsEditing = false;
                        state.EditError = null;
                        state.TranslatedText = null;
                        state.ShowingTranslation = false;
                        state.TranslationError = null;
                    }

                    PublishVisibleState();
                    return true;
                }

                GetOrCreateState(commentId).EditError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Could not update comment. Try again shortly."
                    : result.ErrorMessage;
                PublishVisibleState();
                return false;
            });
    }

    public Task<bool> DeleteCommentAsync(string commentId)
    {
        if (string.IsNullOrWhiteSpace(commentId))
            return Task.FromResult(false);

        return RunNodeActionAsync(
            commentId,
            prepare: (comment, state) =>
            {
                if (!comment.CanDelete || state.IsDeleting)
                    return false;
                state.IsDeleting = true;
                state.DeleteError = null;
                return true;
            },
            executeAsync: _ => _comments.DeleteCommentAsync(commentId),
            clearBusy: static s => s.IsDeleting = false,
            onError: static () => new YouTubeCommentActionResult(false, "Could not delete comment. Try again shortly."),
            logMessage: "Failed to delete comment {CommentId}",
            applyResult: result =>
            {
                if (result.IsSuccess)
                {
                    RemoveCommentTree(commentId);
                    Publish(_topLevelCommentIds.Count == 0 ? CommentsViewStatus.Empty : CommentsViewStatus.List,
                        _topLevelCommentIds.Count == 0 ? "No comments are available for this video." : State.StatusMessage);
                    return true;
                }

                GetOrCreateState(commentId).DeleteError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Could not delete comment. Try again shortly."
                    : result.ErrorMessage;
                PublishVisibleState();
                return false;
            });
    }

    public void ToggleCommentTextExpanded(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || !_commentsById.ContainsKey(commentId))
                return;

            var state = GetOrCreateState(commentId);
            state.TextExpanded = !state.TextExpanded;
            PublishVisibleState();
        }
    }

    public void CollapseReplies(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId))
                return;

            var changed = _collapsingParentIds.Remove(commentId);
            if (_nodeStates.TryGetValue(commentId, out var state) && state.RepliesExpanded)
            {
                state.RepliesExpanded = false;
                state.ManuallyCollapsed = true;
                changed = true;
            }

            if (changed)
                PublishVisibleState();
        }
    }

    public void BeginCollapseReplies(string commentId, int animationDurationMs = 190)
    {
        long generation;
        string? videoId;
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) ||
                GetStateOrDefault(commentId) is not { RepliesExpanded: true } state ||
                _collapsingParentIds.Contains(commentId))
                return;

            var hasLoadedChildren = _repliesByParentId.TryGetValue(commentId, out var children) && children.Count > 0;
            if (!hasLoadedChildren || animationDurationMs <= 0)
            {
                state.RepliesExpanded = false;
                state.ManuallyCollapsed = true;
                PublishVisibleState();
                return;
            }

            _collapsingParentIds.Add(commentId);
            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        FinishCollapseAfterDelayAsync(commentId, generation, videoId, animationDurationMs).FireAndForget(Logger);
    }

    public void ToggleReplies(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || !_commentsById.TryGetValue(commentId, out var comment))
                return;

            var hasLoadedReplies = _repliesByParentId.ContainsKey(commentId);
            if (!hasLoadedReplies && !comment.HasMoreReplies)
                return;

            var state = GetOrCreateState(commentId);
            if (state.RepliesExpanded)
            {
                state.RepliesExpanded = false;
                state.ManuallyCollapsed = true;
                PublishVisibleState();
                return;
            }

            state.RepliesExpanded = true;
            state.ManuallyCollapsed = false;

            if (hasLoadedReplies || !comment.HasMoreReplies || state.IsLoadingReplies)
            {
                PublishVisibleState();
                return;
            }
        }

        LoadMoreRepliesAsync(commentId).FireAndForget(Logger);
    }

    public Task LoadMoreRepliesAsync(string parentCommentId)
    {
        return RunNodeActionAsync(
            parentCommentId,
            prepare: (parent, state) =>
            {
                if (_videoId is null || !parent.HasMoreReplies || state.IsLoadingReplies)
                    return false;
                state.RepliesExpanded = true;
                state.IsLoadingReplies = true;
                return true;
            },
            executeAsync: _ => _comments.LoadRepliesAsync(parentCommentId),
            clearBusy: static s => s.IsLoadingReplies = false,
            onError: static () => new YouTubeCommentsResult([], false, "Could not load replies."),
            logMessage: "Failed to load replies for comment {CommentId}",
            applyResult: result =>
            {
                if (result.IsSuccess)
                    MergeComments(result.Comments);
                else if (!_repliesByParentId.TryGetValue(parentCommentId, out var existing) || existing.Count == 0)
                    ClearFlagLocked(parentCommentId, static s => s.RepliesExpanded = false);

                PublishVisibleState();
                return true;
            });
    }

    public Task ToggleTranslationAsync(string commentId)
    {
        var targetLanguage = preferences?.GetPreferences().GetEffectiveYouTubeLanguage()
                             ?? AppPreferences.DefaultYouTubeLanguage;
        return RunNodeActionAsync(
            commentId,
            prepare: (_, state) =>
            {
                if (state.IsTranslating)
                    return false;
                if (state.TranslatedText is not null)
                {
                    state.ShowingTranslation = !state.ShowingTranslation;
                    state.TranslationError = null;
                    PublishVisibleState();
                    return false;
                }

                state.IsTranslating = true;
                state.TranslationError = null;
                return true;
            },
            executeAsync: comment => _comments.TranslateCommentAsync(commentId, comment.Text, targetLanguage),
            clearBusy: static s => s.IsTranslating = false,
            onError: static () => new YouTubeCommentTranslationResult(false, ErrorMessage: "Could not translate comment."),
            logMessage: "Failed to translate comment {CommentId}",
            applyResult: result =>
            {
                var state = GetOrCreateState(commentId);
                if (result.IsSuccess && !string.IsNullOrEmpty(result.TranslatedText))
                {
                    state.TranslatedText = result.TranslatedText;
                    state.ShowingTranslation = true;
                    state.TranslationError = null;
                }
                else
                {
                    state.TranslationError = result.ErrorMessage ?? "Could not translate comment.";
                }

                PublishVisibleState();
                return true;
            },
            publishOnCancel: false);
    }

    public async Task ToggleLikeAsync(string commentId)
    {
        YouTubeComment original = null!;
        var targetLiked = false;
        var shouldShowNotification = false;

        await RunNodeActionAsync(
            commentId,
            prepare: (comment, state) =>
            {
                if (!comment.CanLike || state.IsLiking)
                    return false;

                original = comment;
                targetLiked = !comment.IsLiked;
                state.IsLiking = true;
                _commentsById[commentId] = comment with
                {
                    IsLiked = targetLiked,
                    LikeCount = Math.Max(0, comment.LikeCount + (targetLiked ? 1 : -1))
                };
                return true;
            },
            executeAsync: _ => _comments.SetCommentLikeAsync(commentId, targetLiked),
            clearBusy: static s => s.IsLiking = false,
            onError: static () => false,
            logMessage: "Failed to toggle like for comment {CommentId}",
            applyResult: success =>
            {
                if (!success)
                {
                    if (_commentsById.ContainsKey(commentId))
                        _commentsById[commentId] = original;
                    PublishVisibleState();
                    shouldShowNotification = true;
                }

                return success;
            },
            publishOnCancel: false).ConfigureAwait(false);

        if (shouldShowNotification)
            notifications?.ShowToast(targetLiked ? "Could not like comment." : "Could not remove like.");
    }

    public async Task LoadMoreAsync()
    {
        if (_disposed || _videoId is null || !_hasLoadedCurrentVideo || !_hasMore)
            return;

        CancellationTokenSource cancellation;
        long generation;
        string videoId;
        YouTubeCommentSort sort;

        lock (_loadGate)
        {
            if (_loadCancellation is not null || _loadMoreCancellation is not null)
                return;

            cancellation = new CancellationTokenSource();
            _loadMoreCancellation = cancellation;
            generation = ++_loadMoreGeneration;
            _paginationError = null;
            videoId = _videoId;
            sort = _sort;
        }

        Publish(State.Status, State.StatusMessage, true);

        var cancellationToken = cancellation.Token;
        YouTubeCommentsResult result;
        try
        {
            result = await _comments.LoadNextPageAsync(PageSizeIncrement, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to load more comments for video");
            result = new YouTubeCommentsResult([], false, "Could not load more comments.");
        }

        lock (_loadGate)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || generation != _loadMoreGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal) || _sort != sort)
                return;

            if (ReferenceEquals(_loadMoreCancellation, cancellation))
            {
                _loadMoreCancellation = null;
                cancellation.Dispose();
            }

            if (result.IsSuccess)
            {
                _hasMore = result.HasMore;
                _paginationError = null;
                MergeComments(result.Comments);
                Publish(CommentsViewStatus.List, result.StatusMessage);
            }
            else
            {
                _paginationError = string.IsNullOrWhiteSpace(result.StatusMessage)
                    ? "Could not load more comments."
                    : result.StatusMessage;
                Publish(CommentsViewStatus.List, State.StatusMessage);
            }
        }
    }

    private async Task<bool> RunNodeActionAsync<TResult>(
        string commentId,
        Func<YouTubeComment, CommentNodeState, bool> prepare,
        Func<YouTubeComment, Task<TResult>> executeAsync,
        Action<CommentNodeState> clearBusy,
        Func<TResult> onError,
        string logMessage,
        Func<TResult, bool> applyResult,
        bool publishOnCancel = true)
    {
        if (string.IsNullOrWhiteSpace(commentId))
            return false;

        YouTubeComment target;
        long generation;
        string? videoId;

        lock (_loadGate)
        {
            if (_disposed || !_commentsById.TryGetValue(commentId, out target!))
                return false;

            var state = GetOrCreateState(commentId);
            if (!prepare(target, state))
                return false;

            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        var (canceled, result) = await RunGuardedAsync(
            generation,
            videoId,
            () => executeAsync(target),
            () => ClearFlagLocked(commentId, clearBusy),
            onError,
            logMessage,
            commentId,
            publishOnCancel).ConfigureAwait(false);
        if (canceled)
            return false;

        lock (_loadGate)
        {
            ClearFlagLocked(commentId, clearBusy);
            return IsCurrentGenerationLocked(generation, videoId) && applyResult(result);
        }
    }

    private async Task FinishCollapseAfterDelayAsync(
        string commentId,
        long generation,
        string? videoId,
        int animationDurationMs)
    {
        await Task.Delay(animationDurationMs).ConfigureAwait(false);

        lock (_loadGate)
        {
            if (!IsCurrentGenerationLocked(generation, videoId) || !_collapsingParentIds.Remove(commentId))
                return;

            var state = GetOrCreateState(commentId);
            state.RepliesExpanded = false;
            state.ManuallyCollapsed = true;
            PublishVisibleState();
        }
    }

    private void StartLoad()
    {
        if (_disposed || _videoId is null)
            return;

        CancelLoad();
        _hasLoadedCurrentVideo = false;
        _hasMore = false;
        ClearComments();
        Publish(CommentsViewStatus.Loading, string.Empty);
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        var generation = ++_loadGeneration;
        LoadCommentsAsync(_videoId, _sort, generation, cancellation).FireAndForget(Logger);
    }

    private async Task LoadCommentsAsync(string videoId, YouTubeCommentSort sort, long generation,
        CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        YouTubeCommentsResult result;
        try
        {
            result = await _comments.LoadFirstPageAsync(videoId, sort, InitialPageSize, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to load comments for video");
            result = new YouTubeCommentsResult([], false, DefaultErrorMessage);
        }

        lock (_loadGate)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return;

            if (ReferenceEquals(_loadCancellation, cancellation))
            {
                _loadCancellation = null;
                cancellation.Dispose();
            }

            _hasLoadedCurrentVideo = true;
            if (!result.IsSuccess)
            {
                _hasMore = false;
                ClearComments();
                Publish(CommentsViewStatus.Error,
                    string.IsNullOrWhiteSpace(result.StatusMessage) ? DefaultErrorMessage : result.StatusMessage);
                return;
            }

            _hasMore = result.HasMore;
            ApplyComments(result.Comments);
            Publish(result.Comments.Count == 0 ? CommentsViewStatus.Empty : CommentsViewStatus.List,
                result.StatusMessage);
        }
    }

    private void RemoveCommentTree(string commentId)
    {
        if (_commentsById.TryGetValue(commentId, out var removed) &&
            !string.IsNullOrWhiteSpace(removed.ParentId) &&
            _repliesByParentId.TryGetValue(removed.ParentId, out var siblingReplies))
        {
            siblingReplies.RemoveAll(r => string.Equals(r.Id, commentId, StringComparison.Ordinal));
            if (_commentsById.TryGetValue(removed.ParentId, out var parent))
                _commentsById[removed.ParentId] = parent with { ReplyCount = Math.Max(0, parent.ReplyCount - 1) };
        }

        var toRemove = new Queue<string>();
        toRemove.Enqueue(commentId);
        while (toRemove.Count > 0)
        {
            var id = toRemove.Dequeue();
            _commentsById.Remove(id);
            _topLevelCommentIds.RemoveAll(t => string.Equals(t, id, StringComparison.Ordinal));
            _collapsingParentIds.Remove(id);
            _nodeStates.Remove(id);

            if (!_repliesByParentId.Remove(id, out var children)) continue;
            foreach (var child in children)
                toRemove.Enqueue(child.Id);
        }
    }

    private void ApplyComments(IReadOnlyList<YouTubeComment> comments)
    {
        _commentsById.Clear();
        MergeComments(comments);
    }

    private void MergeComments(IReadOnlyList<YouTubeComment> comments)
    {
        if (comments.Count == 0)
            return;

        foreach (var comment in comments)
            _commentsById[comment.Id] = comment;

        RebuildCommentTree();
    }

    private void RebuildCommentTree()
    {
        _repliesByParentId.Clear();
        _topLevelCommentIds.Clear();

        var rawRepliesByParentId = new Dictionary<string, List<YouTubeComment>>(StringComparer.Ordinal);
        foreach (var comment in _commentsById.Values)
        {
            if (string.IsNullOrWhiteSpace(comment.ParentId) || !_commentsById.ContainsKey(comment.ParentId))
            {
                _topLevelCommentIds.Add(comment.Id);
                continue;
            }

            if (!rawRepliesByParentId.TryGetValue(comment.ParentId, out var replies))
                rawRepliesByParentId[comment.ParentId] = replies = [];
            replies.Add(comment);
        }

        var topLevelSet = new HashSet<string>(_topLevelCommentIds, StringComparer.Ordinal);
        foreach (var (parentId, replies) in rawRepliesByParentId)
        {
            if (!topLevelSet.Contains(parentId))
            {
                AddReplies(parentId, replies);
                continue;
            }

            // Reconstruct nested reply-to-reply threads from leading @mentions in YouTube's flat reply stream.
            var latestReplyByAuthor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var reply in replies)
            {
                var effectiveParentId = parentId;
                var replyAuthorKey = NormalizeAuthorHandle(reply.AuthorName);
                var mentionedHandle = ExtractLeadingMention(reply.Text);
                if (!string.IsNullOrEmpty(mentionedHandle) &&
                    !string.Equals(mentionedHandle, replyAuthorKey, StringComparison.OrdinalIgnoreCase) &&
                    latestReplyByAuthor.TryGetValue(mentionedHandle, out var targetReplyId) &&
                    !string.Equals(targetReplyId, reply.Id, StringComparison.Ordinal))
                {
                    effectiveParentId = targetReplyId;
                    var targetState = GetOrCreateState(targetReplyId);
                    if (!targetState.ManuallyCollapsed)
                        targetState.RepliesExpanded = true;
                }

                AddReplies(effectiveParentId, [reply]);
                if (!string.IsNullOrEmpty(replyAuthorKey))
                    latestReplyByAuthor[replyAuthorKey] = reply.Id;
            }
        }
    }

    private void AddReplies(string parentId, IReadOnlyList<YouTubeComment> replies)
    {
        if (!_repliesByParentId.TryGetValue(parentId, out var list))
            _repliesByParentId[parentId] = list = new List<YouTubeComment>(replies.Count);
        list.AddRange(replies);
    }

    private static string? NormalizeAuthorHandle(string? authorName)
    {
        if (string.IsNullOrWhiteSpace(authorName))
            return null;
        var trimmed = authorName.Trim().TrimStart('@');
        return trimmed.Length > 0 ? trimmed : null;
    }

    internal static string? ExtractLeadingMention(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var index = 0;
        while (index < text.Length && IsIgnorableWhitespaceOrZeroWidth(text[index]))
            index++;

        if (index >= text.Length || text[index] != '@')
            return null;

        var start = ++index;
        while (index < text.Length && !IsIgnorableWhitespaceOrZeroWidth(text[index]))
            index++;

        var end = index;
        while (end > start && text[end - 1] is ':' or ',' or ';' or ')' or ']')
            end--;

        return end > start ? text[start..end] : null;
    }

    private static bool IsIgnorableWhitespaceOrZeroWidth(char ch) =>
        char.IsWhiteSpace(ch) || ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u00A0';

    private int CountLoadedDescendants(string commentId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { commentId };
        return Count(commentId);

        int Count(string id)
        {
            if (!_repliesByParentId.TryGetValue(id, out var children))
                return 0;
            var sum = 0;
            foreach (var child in children)
                if (visited.Add(child.Id))
                    sum += 1 + Count(child.Id);
            return sum;
        }
    }

    private void ClearComments()
    {
        _commentsById.Clear();
        _repliesByParentId.Clear();
        _topLevelCommentIds.Clear();
        _collapsingParentIds.Clear();
        _nodeStates.Clear();
        _isPostingComment = false;
        _postCommentError = null;
        _paginationError = null;
        _cachedRowStates.Clear();
    }

    private void PublishVisibleState()
    {
        if (State.Status is CommentsViewStatus.List or CommentsViewStatus.Empty)
            Publish(State.Status, State.StatusMessage, State.IsLoadingMore);
    }

    private void Publish(CommentsViewStatus status, string statusMessage, bool isLoadingMore = false)
    {
        State = new CommentsViewState(
            status,
            BuildVisibleComments(),
            statusMessage,
            isLoadingMore,
            _hasMore,
            IsPostingComment: _isPostingComment,
            PostCommentError: _postCommentError,
            PaginationError: _paginationError);
        OnPropertyChanged(nameof(State));
        StateChanged?.Invoke(this, State);
    }

    private IReadOnlyList<CommentRowState> BuildVisibleComments()
    {
        if (_commentsById.Count == 0)
        {
            _cachedRowStates.Clear();
            return [];
        }

        var visibleNodes = new List<VisibleCommentNode>(_commentsById.Count);
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _topLevelCommentIds.Count; i++)
            AddVisibleComment(_topLevelCommentIds[i], 0, i == 0, i == _topLevelCommentIds.Count - 1,
                EquatableArray<bool>.Empty, EquatableArray<string>.Empty, visibleNodes, ancestors, null);

        var visibleComments = new CommentRowState[visibleNodes.Count];
        var nextCache = new Dictionary<string, CommentRowState>(visibleNodes.Count, StringComparer.Ordinal);
        var previousVisible = State.VisibleComments;
        var allUnchanged = previousVisible.Count == visibleNodes.Count;
        string? currentRootId = null;

        for (var index = 0; index < visibleNodes.Count; index++)
        {
            var (commentId, depth, isFirstSibling, isLastSibling, ancestorHasMoreSiblings, ancestorCommentIds,
                loadMoreRepliesParentId) = visibleNodes[index];
            if (depth == 0)
                currentRootId = commentId;

            var isLastInThread = index == visibleNodes.Count - 1 || visibleNodes[index + 1].Depth == 0;
            var comment = _commentsById[commentId];
            var state = GetStateOrDefault(commentId);
            var translatedText = state?.TranslatedText;
            var hasTranslated = translatedText is not null;
            var loadedReplyCount = _repliesByParentId.TryGetValue(commentId, out var replies) ? replies.Count : 0;

            var loadMoreRemaining = 0;
            if (loadMoreRepliesParentId is not null &&
                _commentsById.TryGetValue(loadMoreRepliesParentId, out var loadMoreParent))
                loadMoreRemaining = Math.Max(0, loadMoreParent.ReplyCount - CountLoadedDescendants(loadMoreRepliesParentId));

            var replyToAuthorName = depth > 0 && ancestorCommentIds.Count > 0 &&
                                    _commentsById.TryGetValue(ancestorCommentIds[^1], out var parentComment)
                ? parentComment.AuthorName
                : null;

            var isCollapsing = _collapsingParentIds.Count > 0 &&
                               ancestorCommentIds.AsSpan().Length > 0 &&
                               HasCollapsingAncestor(ancestorCommentIds);

            var candidate = new CommentRowState(
                comment,
                Math.Max(comment.ReplyCount, loadedReplyCount),
                state?.RepliesExpanded == true,
                hasTranslated || state?.IsTranslating == true || comment.CanTranslate,
                hasTranslated && state!.ShowingTranslation,
                state?.IsTranslating == true,
                translatedText,
                state?.TranslationError,
                depth,
                isLastSibling,
                ancestorHasMoreSiblings,
                comment.HasMoreReplies,
                state?.IsLoadingReplies == true,
                loadMoreRepliesParentId,
                loadMoreRepliesParentId is not null && GetStateOrDefault(loadMoreRepliesParentId)?.IsLoadingReplies == true,
                isFirstSibling,
                isLastInThread,
                currentRootId,
                comment.CanEdit,
                comment.CanDelete,
                state?.IsEditing == true,
                state?.IsSavingEdit == true,
                state?.EditError,
                state?.IsDeleting == true,
                state?.DeleteError,
                state?.TextExpanded == true,
                comment.CanReply,
                state?.IsReplying == true,
                state?.IsPostingReply == true,
                state?.ReplyDraft,
                state?.ReplyError,
                ancestorCommentIds,
                loadMoreRemaining,
                replyToAuthorName,
                isCollapsing);

            var resolved = _cachedRowStates.TryGetValue(commentId, out var existing) && existing == candidate
                ? existing
                : candidate;

            visibleComments[index] = resolved;
            nextCache[commentId] = resolved;
            if (allUnchanged && !ReferenceEquals(previousVisible[index], resolved))
                allUnchanged = false;
        }

        _cachedRowStates = nextCache;
        return allUnchanged ? previousVisible : Array.AsReadOnly(visibleComments);
    }

    private bool HasCollapsingAncestor(EquatableArray<string> ancestorCommentIds)
    {
        foreach (var id in ancestorCommentIds.AsSpan())
            if (_collapsingParentIds.Contains(id))
                return true;
        return false;
    }

    private void AddVisibleComment(
        string commentId,
        int depth,
        bool isFirstSibling,
        bool isLastSibling,
        EquatableArray<bool> ancestorHasMoreSiblings,
        EquatableArray<string> ancestorCommentIds,
        List<VisibleCommentNode> visibleNodes,
        HashSet<string> ancestors,
        string? loadMoreRepliesParentId)
    {
        if (!ancestors.Add(commentId))
            return;

        visibleNodes.Add(new VisibleCommentNode(
            commentId, depth, isFirstSibling, isLastSibling,
            ancestorHasMoreSiblings, ancestorCommentIds, loadMoreRepliesParentId));

        if (GetStateOrDefault(commentId)?.RepliesExpanded == true &&
            _commentsById.TryGetValue(commentId, out var comment) &&
            _repliesByParentId.TryGetValue(commentId, out var replies) &&
            replies.Count > 0)
        {
            EquatableArray<bool> nextAncestors = depth == 0
                ? EquatableArray<bool>.Empty
                : [.. ancestorHasMoreSiblings, !isLastSibling];
            EquatableArray<string> nextAncestorIds = [.. ancestorCommentIds, commentId];
            for (var i = 0; i < replies.Count; i++)
                AddVisibleComment(
                    replies[i].Id, depth + 1, i == 0, i == replies.Count - 1,
                    nextAncestors, nextAncestorIds, visibleNodes, ancestors, null);

            if (comment.HasMoreReplies && visibleNodes.Count > 0 && visibleNodes[^1].LoadMoreRepliesParentId is null)
                visibleNodes[^1] = visibleNodes[^1] with { LoadMoreRepliesParentId = commentId };
        }

        ancestors.Remove(commentId);
    }

    private void CancelLoad()
    {
        lock (_loadGate)
        {
            _loadGeneration++;
            _loadMoreGeneration++;
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = null;
            _loadMoreCancellation?.Cancel();
            _loadMoreCancellation?.Dispose();
            _loadMoreCancellation = null;
        }
    }

    private CommentNodeState? GetStateOrDefault(string commentId) => _nodeStates.GetValueOrDefault(commentId);

    private CommentNodeState GetOrCreateState(string commentId) =>
        _nodeStates.TryGetValue(commentId, out var state) ? state : _nodeStates[commentId] = new CommentNodeState();

    private void ClearFlagLocked(string commentId, Action<CommentNodeState> clear)
    {
        if (_nodeStates.TryGetValue(commentId, out var state))
            clear(state);
    }

    private bool IsCurrentGenerationLocked(long generation, string? videoId) =>
        !_disposed && generation == _loadGeneration && string.Equals(_videoId, videoId, StringComparison.Ordinal);

    private async Task<(bool Canceled, TResult Result)> RunGuardedAsync<TResult>(
        long generation,
        string? videoId,
        Func<Task<TResult>> executeAsync,
        Action onCancelLocked,
        Func<TResult> onError,
        string errorLogMessage,
        object? logArg = null,
        bool publishOnCancel = true)
    {
        try
        {
            return (false, await executeAsync().ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                onCancelLocked();
                if (publishOnCancel && IsCurrentGenerationLocked(generation, videoId))
                    PublishVisibleState();
            }

            return (true, default!);
        }
        catch (Exception exception)
        {
            if (logArg is not null)
                Logger.Warning(exception, errorLogMessage, logArg);
            else
                Logger.Warning(exception, errorLogMessage);
            return (false, onError());
        }
    }

    private static YouTubeComment ResolvePostedAuthor(
        YouTubeComment posted,
        string? fallbackName,
        string? fallbackAvatar,
        string defaultName)
    {
        var isPlaceholder = string.IsNullOrWhiteSpace(posted.AuthorName) ||
                            string.Equals(posted.AuthorName, "YouTube user", StringComparison.Ordinal) ||
                            string.Equals(posted.AuthorName, "You", StringComparison.Ordinal);
        var resolvedAuthor = isPlaceholder && !string.IsNullOrWhiteSpace(fallbackName)
            ? fallbackName
            : posted.AuthorName;
        var resolvedAvatar = string.IsNullOrWhiteSpace(posted.AuthorAvatarUrl)
            ? fallbackAvatar
            : posted.AuthorAvatarUrl;

        return posted with
        {
            AuthorName = string.IsNullOrWhiteSpace(resolvedAuthor) ? defaultName : resolvedAuthor,
            AuthorAvatarUrl = resolvedAvatar
        };
    }

    private sealed class CommentNodeState
    {
        public string? DeleteError;
        public string? EditError;
        public bool IsDeleting;
        public bool IsEditing;
        public bool IsLiking;
        public bool IsLoadingReplies;
        public bool IsPostingReply;
        public bool IsReplying;
        public bool IsSavingEdit;
        public bool IsTranslating;
        public bool ManuallyCollapsed;
        public bool RepliesExpanded;
        public string? ReplyDraft;
        public string? ReplyError;
        public bool ShowingTranslation;
        public bool TextExpanded;
        public string? TranslatedText;
        public string? TranslationError;
    }

    private readonly record struct VisibleCommentNode(
        string CommentId,
        int Depth,
        bool IsFirstSibling,
        bool IsLastSibling,
        EquatableArray<bool> AncestorHasMoreSiblings,
        EquatableArray<string> AncestorCommentIds,
        string? LoadMoreRepliesParentId);
}
