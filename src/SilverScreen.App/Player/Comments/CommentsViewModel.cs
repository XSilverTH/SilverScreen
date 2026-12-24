using System.ComponentModel;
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
    IReadOnlyList<bool>? AncestorHasMoreSiblings = null,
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
    IReadOnlyList<string>? AncestorCommentIds = null,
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
    INotificationService? notifications = null) : INotifyPropertyChanged, IDisposable
{
    public const int InitialPageSize = 20;
    public const int PageSizeIncrement = InitialPageSize;
    private const string DefaultErrorMessage = "Comments could not be loaded. Try again shortly.";
    private static readonly ILogger Logger = Log.ForContext<CommentsViewModel>();
    private readonly IYouTubeCommentService _comments = comments ?? throw new ArgumentNullException(nameof(comments));
    private readonly HashSet<string> _collapsingParentIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, YouTubeComment> _commentsById = [];
    private readonly Dictionary<string, string> _deleteErrors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deletingIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _editErrors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _editingIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedCommentIds = [];
    private readonly HashSet<string> _expandedTextCommentIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _likingIds = new(StringComparer.Ordinal);
    private readonly Lock _loadGate = new();
    private readonly HashSet<string> _loadingRepliesIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _manuallyCollapsedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _postingReplyIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<YouTubeComment>> _repliesByParentId = [];
    private readonly Dictionary<string, string> _replyDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _replyErrors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _replyingIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _savingEditIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _showingTranslationIds = new(StringComparer.Ordinal);
    private readonly List<string> _topLevelCommentIds = [];
    private readonly Dictionary<string, string> _translatedTexts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _translatingIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _translationErrors = new(StringComparer.Ordinal);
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

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelLoad();
        PropertyChanged = null;
        StateChanged = null;
        _commentsById.Clear();
        _repliesByParentId.Clear();
        _topLevelCommentIds.Clear();
        _expandedCommentIds.Clear();
        _collapsingParentIds.Clear();
        _manuallyCollapsedIds.Clear();
        _expandedTextCommentIds.Clear();
        _cachedRowStates.Clear();
        _comments.Clear();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<CommentsViewState>? StateChanged;

    public void SetVideo(string? videoId)
    {
        var validVideoId = videoId is not null && PlaybackRequest.LooksLikeYouTubeVideoId(videoId)
            ? videoId
            : null;
        SetTarget(validVideoId);
    }

    public void SetPost(string? postId)
    {
        var validPostId = YouTubeUrlParser.IsValidPostId(postId) ? postId!.Trim() : null;
        SetTarget(validPostId);
    }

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
        if (_disposed || _videoId is null || _hasLoadedCurrentVideo || _loadCancellation is not null)
            return;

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

        YouTubeCommentPostResult result;
        try
        {
            result = await _comments.PostCommentAsync(videoId, trimmedText).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                _isPostingComment = false;
                if (!_disposed && generation == _loadGeneration &&
                    string.Equals(_videoId, videoId, StringComparison.Ordinal))
                    PublishVisibleState();
            }

            return false;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to post comment for video {VideoId}", videoId);
            result = new YouTubeCommentPostResult(false, ErrorMessage: "Could not post comment. Try again shortly.");
        }

        lock (_loadGate)
        {
            _isPostingComment = false;
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return false;

            if (result is { IsSuccess: true, Comment: { } posted })
            {
                var resolvedAuthor = string.IsNullOrWhiteSpace(posted.AuthorName) ||
                                     string.Equals(posted.AuthorName, "YouTube user", StringComparison.Ordinal) ||
                                     string.Equals(posted.AuthorName, "You", StringComparison.Ordinal)
                    ? string.IsNullOrWhiteSpace(authorName) ? posted.AuthorName : authorName
                    : posted.AuthorName;
                var resolvedAvatar = string.IsNullOrWhiteSpace(posted.AuthorAvatarUrl)
                    ? authorAvatarUrl
                    : posted.AuthorAvatarUrl;

                var comment = posted with
                {
                    AuthorName = string.IsNullOrWhiteSpace(resolvedAuthor) ? "You" : resolvedAuthor,
                    AuthorAvatarUrl = resolvedAvatar
                };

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
            if (_disposed ||
                string.IsNullOrWhiteSpace(commentId) ||
                !_commentsById.TryGetValue(commentId, out var comment) ||
                !comment.CanReply ||
                _deletingIds.Contains(commentId))
                return;

            _replyingIds.Add(commentId);
            _replyErrors.Remove(commentId);
            if (!_replyDrafts.ContainsKey(commentId) &&
                !string.IsNullOrWhiteSpace(comment.ParentId) &&
                !string.IsNullOrWhiteSpace(comment.AuthorName))
            {
                var mention = comment.AuthorName.StartsWith('@')
                    ? comment.AuthorName
                    : $"@{comment.AuthorName}";
                _replyDrafts[commentId] = $"{mention} ";
            }

            PublishVisibleState();
        }
    }

    public void UpdateReplyDraft(string commentId, string text)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) || !_replyingIds.Contains(commentId))
                return;

            _replyDrafts[commentId] = text;
            if (_replyErrors.Remove(commentId))
                PublishVisibleState();
        }
    }

    public void CancelReply(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) || _postingReplyIds.Contains(commentId))
                return;

            var changed = _replyingIds.Remove(commentId);
            changed |= _replyDrafts.Remove(commentId);
            changed |= _replyErrors.Remove(commentId);
            if (changed)
                PublishVisibleState();
        }
    }

    public async Task<bool> PostReplyAsync(
        string commentId,
        string text,
        string? authorName = null,
        string? authorAvatarUrl = null)
    {
        if (string.IsNullOrWhiteSpace(commentId) || string.IsNullOrWhiteSpace(text))
            return false;

        long generation;
        string? videoId;
        var trimmedText = text.Trim();

        lock (_loadGate)
        {
            if (_disposed ||
                _postingReplyIds.Contains(commentId) ||
                _deletingIds.Contains(commentId) ||
                !_commentsById.TryGetValue(commentId, out var target) ||
                !target.CanReply)
                return false;
            _postingReplyIds.Add(commentId);
            _replyErrors.Remove(commentId);
            _replyDrafts[commentId] = trimmedText;
            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        YouTubeCommentPostResult result;
        try
        {
            result = await _comments.PostReplyAsync(commentId, trimmedText).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                _postingReplyIds.Remove(commentId);
                if (!_disposed && generation == _loadGeneration &&
                    string.Equals(_videoId, videoId, StringComparison.Ordinal))
                    PublishVisibleState();
            }

            return false;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to post reply to comment {CommentId}", commentId);
            result = new YouTubeCommentPostResult(false, ErrorMessage: "Could not post reply. Try again shortly.");
        }

        lock (_loadGate)
        {
            _postingReplyIds.Remove(commentId);
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return false;

            if (result is { IsSuccess: true, Comment: { } posted })
            {
                var resolvedAuthor = string.IsNullOrWhiteSpace(posted.AuthorName) ||
                                     string.Equals(posted.AuthorName, "YouTube user", StringComparison.Ordinal) ||
                                     string.Equals(posted.AuthorName, "You", StringComparison.Ordinal)
                    ? string.IsNullOrWhiteSpace(authorName) ? posted.AuthorName : authorName
                    : posted.AuthorName;
                var resolvedAvatar = string.IsNullOrWhiteSpace(posted.AuthorAvatarUrl)
                    ? authorAvatarUrl
                    : posted.AuthorAvatarUrl;

                var reply = posted with
                {
                    ParentId = commentId,
                    AuthorName = string.IsNullOrWhiteSpace(resolvedAuthor) ? "You" : resolvedAuthor,
                    AuthorAvatarUrl = resolvedAvatar
                };

                var alreadyExists = _commentsById.ContainsKey(reply.Id);
                _commentsById[reply.Id] = reply;
                if (!alreadyExists)
                {
                    if (!_repliesByParentId.TryGetValue(commentId, out var replies))
                    {
                        replies = [];
                        _repliesByParentId[commentId] = replies;
                    }

                    replies.Add(reply);
                    if (_commentsById.TryGetValue(commentId, out var parent))
                        _commentsById[commentId] = parent with { ReplyCount = parent.ReplyCount + 1 };
                }

                _expandedCommentIds.Add(commentId);
                _replyingIds.Remove(commentId);
                _replyDrafts.Remove(commentId);
                _replyErrors.Remove(commentId);
                Publish(CommentsViewStatus.List, State.StatusMessage);
                return true;
            }

            _replyErrors[commentId] = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Could not post reply. Try again shortly."
                : result.ErrorMessage;
            PublishVisibleState();
            return false;
        }
    }

    public void BeginEdit(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed ||
                string.IsNullOrWhiteSpace(commentId) ||
                !_commentsById.TryGetValue(commentId, out var comment) ||
                !comment.CanEdit ||
                _deletingIds.Contains(commentId))
                return;

            _editingIds.Add(commentId);
            _editErrors.Remove(commentId);
            PublishVisibleState();
        }
    }

    public void CancelEdit(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(commentId) || _savingEditIds.Contains(commentId))
                return;

            if (_editingIds.Remove(commentId) | _editErrors.Remove(commentId))
                PublishVisibleState();
        }
    }

    public async Task<bool> SaveEditAsync(string commentId, string newText)
    {
        if (string.IsNullOrWhiteSpace(commentId) || string.IsNullOrWhiteSpace(newText))
            return false;

        long generation;
        string? videoId;
        var trimmedText = newText.Trim();

        lock (_loadGate)
        {
            if (_disposed ||
                _savingEditIds.Contains(commentId) ||
                _deletingIds.Contains(commentId) ||
                !_commentsById.TryGetValue(commentId, out var original) ||
                !original.CanEdit)
                return false;
            _savingEditIds.Add(commentId);
            _editErrors.Remove(commentId);
            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        YouTubeCommentPostResult result;
        try
        {
            result = await _comments.UpdateCommentAsync(commentId, trimmedText).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                _savingEditIds.Remove(commentId);
                if (!_disposed && generation == _loadGeneration &&
                    string.Equals(_videoId, videoId, StringComparison.Ordinal))
                    PublishVisibleState();
            }

            return false;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to update comment {CommentId}", commentId);
            result = new YouTubeCommentPostResult(false, ErrorMessage: "Could not update comment. Try again shortly.");
        }

        lock (_loadGate)
        {
            _savingEditIds.Remove(commentId);
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return false;

            if (result is { IsSuccess: true, Comment: { } updated })
            {
                if (_commentsById.TryGetValue(commentId, out var current))
                    _commentsById[commentId] = updated with
                    {
                        Id = current.Id,
                        AuthorName = string.IsNullOrWhiteSpace(updated.AuthorName) ||
                                     string.Equals(updated.AuthorName, "YouTube user", StringComparison.Ordinal) ||
                                     string.Equals(updated.AuthorName, "You", StringComparison.Ordinal)
                            ? current.AuthorName
                            : updated.AuthorName,
                        AuthorAvatarUrl = string.IsNullOrWhiteSpace(updated.AuthorAvatarUrl)
                            ? current.AuthorAvatarUrl
                            : updated.AuthorAvatarUrl,
                        ParentId = current.ParentId,
                        ReplyCount = current.ReplyCount,
                        HasMoreReplies = current.HasMoreReplies,
                        IsEdited = true
                    };

                _editingIds.Remove(commentId);
                _editErrors.Remove(commentId);
                _translatedTexts.Remove(commentId);
                _showingTranslationIds.Remove(commentId);
                _translationErrors.Remove(commentId);
                PublishVisibleState();
                return true;
            }

            _editErrors[commentId] = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Could not update comment. Try again shortly."
                : result.ErrorMessage;
            PublishVisibleState();
            return false;
        }
    }

    public async Task<bool> DeleteCommentAsync(string commentId)
    {
        if (string.IsNullOrWhiteSpace(commentId))
            return false;

        long generation;
        string? videoId;

        lock (_loadGate)
        {
            if (_disposed ||
                _deletingIds.Contains(commentId) ||
                !_commentsById.TryGetValue(commentId, out var comment) ||
                !comment.CanDelete)
                return false;

            _deletingIds.Add(commentId);
            _deleteErrors.Remove(commentId);
            PublishVisibleState();
            generation = _loadGeneration;
            videoId = _videoId;
        }

        YouTubeCommentActionResult result;
        try
        {
            result = await _comments.DeleteCommentAsync(commentId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                _deletingIds.Remove(commentId);
                if (!_disposed && generation == _loadGeneration &&
                    string.Equals(_videoId, videoId, StringComparison.Ordinal))
                    PublishVisibleState();
            }

            return false;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to delete comment {CommentId}", commentId);
            result = new YouTubeCommentActionResult(false, "Could not delete comment. Try again shortly.");
        }

        lock (_loadGate)
        {
            _deletingIds.Remove(commentId);
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return false;

            if (result.IsSuccess)
            {
                RemoveCommentTree(commentId);
                Publish(_topLevelCommentIds.Count == 0 ? CommentsViewStatus.Empty : CommentsViewStatus.List,
                    _topLevelCommentIds.Count == 0 ? "No comments are available for this video." : State.StatusMessage);
                return true;
            }

            _deleteErrors[commentId] = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Could not delete comment. Try again shortly."
                : result.ErrorMessage;
            PublishVisibleState();
            return false;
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
                _commentsById[removed.ParentId] = parent with
                {
                    ReplyCount = Math.Max(0, parent.ReplyCount - 1)
                };
        }

        var toRemove = new Queue<string>();
        toRemove.Enqueue(commentId);
        while (toRemove.Count > 0)
        {
            var id = toRemove.Dequeue();
            _commentsById.Remove(id);
            _topLevelCommentIds.RemoveAll(t => string.Equals(t, id, StringComparison.Ordinal));
            _expandedCommentIds.Remove(id);
            _collapsingParentIds.Remove(id);
            _manuallyCollapsedIds.Remove(id);
            _expandedTextCommentIds.Remove(id);
            _loadingRepliesIds.Remove(id);
            _translatedTexts.Remove(id);
            _showingTranslationIds.Remove(id);
            _translatingIds.Remove(id);
            _likingIds.Remove(id);
            _translationErrors.Remove(id);
            _editingIds.Remove(id);
            _savingEditIds.Remove(id);
            _editErrors.Remove(id);
            _deletingIds.Remove(id);
            _deleteErrors.Remove(id);

            if (!_repliesByParentId.Remove(id, out var children)) continue;
            foreach (var child in children)
                toRemove.Enqueue(child.Id);
        }
    }

    public void Retry()
    {
        if (_disposed || _videoId is null)
            return;

        StartLoad();
    }

    public void SetSortSelection(uint selected)
    {
        SetSort(selected == 1 ? YouTubeCommentSort.Newest : YouTubeCommentSort.Top);
    }

    private void SetSort(YouTubeCommentSort sort)
    {
        if (sort is not YouTubeCommentSort.Top and not YouTubeCommentSort.Newest)
            throw new ArgumentOutOfRangeException(nameof(sort), sort, null);

        _sort = sort;
        _hasMore = false;
        if (_videoId is not null)
            StartLoad();
    }

    public void ToggleCommentTextExpanded(string commentId)
    {
        lock (_loadGate)
        {
            if (_disposed || !_commentsById.ContainsKey(commentId))
                return;

            if (!_expandedTextCommentIds.Add(commentId))
                _expandedTextCommentIds.Remove(commentId);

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
            if (_expandedCommentIds.Remove(commentId))
            {
                _manuallyCollapsedIds.Add(commentId);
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
            if (_disposed || string.IsNullOrWhiteSpace(commentId))
                return;

            if (!_expandedCommentIds.Contains(commentId) || _collapsingParentIds.Contains(commentId))
                return;

            var hasLoadedChildren = _repliesByParentId.TryGetValue(commentId, out var children) && children.Count > 0;
            if (!hasLoadedChildren || animationDurationMs <= 0)
            {
                _expandedCommentIds.Remove(commentId);
                _manuallyCollapsedIds.Add(commentId);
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

    private async Task FinishCollapseAfterDelayAsync(
        string commentId,
        long generation,
        string? videoId,
        int animationDurationMs)
    {
        await Task.Delay(animationDurationMs).ConfigureAwait(false);

        lock (_loadGate)
        {
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return;

            if (!_collapsingParentIds.Remove(commentId))
                return;

            _expandedCommentIds.Remove(commentId);
            _manuallyCollapsedIds.Add(commentId);
            PublishVisibleState();
        }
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

            if (!_expandedCommentIds.Add(commentId))
            {
                _expandedCommentIds.Remove(commentId);
                _manuallyCollapsedIds.Add(commentId);
                PublishVisibleState();
                return;
            }

            _manuallyCollapsedIds.Remove(commentId);

            var shouldLoadReplies =
                !hasLoadedReplies && comment.HasMoreReplies && !_loadingRepliesIds.Contains(commentId);
            if (!shouldLoadReplies)
            {
                PublishVisibleState();
                return;
            }
        }

        LoadMoreRepliesAsync(commentId).FireAndForget(Logger);
    }

    public async Task LoadMoreRepliesAsync(string parentCommentId)
    {
        long generation;
        string? videoId;
        lock (_loadGate)
        {
            if (_disposed || _videoId is null || !_commentsById.TryGetValue(parentCommentId, out var parent))
                return;

            if (!parent.HasMoreReplies || _loadingRepliesIds.Contains(parentCommentId))
                return;

            _expandedCommentIds.Add(parentCommentId);
            _loadingRepliesIds.Add(parentCommentId);
            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        YouTubeCommentsResult result;
        try
        {
            result = await _comments.LoadRepliesAsync(parentCommentId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                _loadingRepliesIds.Remove(parentCommentId);
                if (!_disposed && generation == _loadGeneration &&
                    string.Equals(_videoId, videoId, StringComparison.Ordinal))
                    PublishVisibleState();
            }

            return;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to load replies for comment {CommentId}", parentCommentId);
            result = new YouTubeCommentsResult([], false, "Could not load replies.");
        }

        lock (_loadGate)
        {
            _loadingRepliesIds.Remove(parentCommentId);
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return;

            if (result.IsSuccess)
                MergeComments(result.Comments);
            else if (!_repliesByParentId.TryGetValue(parentCommentId, out var existing) || existing.Count == 0)
                _expandedCommentIds.Remove(parentCommentId);

            PublishVisibleState();
        }
    }

    public async Task ToggleTranslationAsync(string commentId)
    {
        if (_disposed)
            return;

        YouTubeComment? comment;
        long generation;
        string? videoId;
        lock (_loadGate)
        {
            if (!_commentsById.TryGetValue(commentId, out comment))
                return;

            if (_translatingIds.Contains(commentId))
                return;

            if (_translatedTexts.ContainsKey(commentId))
            {
                if (!_showingTranslationIds.Add(commentId))
                    _showingTranslationIds.Remove(commentId);
                _translationErrors.Remove(commentId);
                PublishVisibleState();
                return;
            }

            _translatingIds.Add(commentId);
            _translationErrors.Remove(commentId);
            generation = _loadGeneration;
            videoId = _videoId;
        }

        PublishVisibleState();

        var targetLanguage = preferences?.GetPreferences().GetEffectiveYouTubeLanguage()
                             ?? AppPreferences.DefaultYouTubeLanguage;
        YouTubeCommentTranslationResult result;
        try
        {
            result = await _comments
                .TranslateCommentAsync(commentId, comment.Text, targetLanguage)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                _translatingIds.Remove(commentId);
            }

            return;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to translate comment {CommentId}", commentId);
            result = new YouTubeCommentTranslationResult(false, ErrorMessage: "Could not translate comment.");
        }

        lock (_loadGate)
        {
            _translatingIds.Remove(commentId);
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return;

            if (result.IsSuccess && !string.IsNullOrEmpty(result.TranslatedText))
            {
                _translatedTexts[commentId] = result.TranslatedText;
                _showingTranslationIds.Add(commentId);
                _translationErrors.Remove(commentId);
            }
            else
            {
                _translationErrors[commentId] = result.ErrorMessage ?? "Could not translate comment.";
            }

            PublishVisibleState();
        }
    }

    public async Task ToggleLikeAsync(string commentId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(commentId))
            return;

        YouTubeComment original;
        bool targetLiked;
        long generation;
        string? videoId;

        lock (_loadGate)
        {
            if (_disposed || _likingIds.Contains(commentId))
                return;

            if (!_commentsById.TryGetValue(commentId, out original!))
                return;

            targetLiked = !original.IsLiked;
            if (!original.CanLike)
                return;

            _likingIds.Add(commentId);
            generation = _loadGeneration;
            videoId = _videoId;

            _commentsById[commentId] = original with
            {
                IsLiked = targetLiked,
                LikeCount = Math.Max(0, original.LikeCount + (targetLiked ? 1 : -1))
            };
        }

        PublishVisibleState();

        var success = false;
        try
        {
            success = await _comments
                .SetCommentLikeAsync(commentId, targetLiked)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_loadGate)
            {
                _likingIds.Remove(commentId);
            }

            return;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to toggle like for comment {CommentId}", commentId);
        }

        var shouldShowNotification = false;
        lock (_loadGate)
        {
            _likingIds.Remove(commentId);
            if (_disposed || generation != _loadGeneration ||
                !string.Equals(_videoId, videoId, StringComparison.Ordinal))
                return;

            if (!success)
            {
                if (_commentsById.ContainsKey(commentId))
                    _commentsById[commentId] = original;
                PublishVisibleState();
                shouldShowNotification = true;
            }
        }

        if (shouldShowNotification)
            notifications?.ShowToast(targetLiked
                ? "Could not like comment."
                : "Could not remove like.");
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
            result = await _comments.LoadNextPageAsync(PageSizeIncrement, cancellationToken)
                .ConfigureAwait(false);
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
                ApplyComments(result.Comments);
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

    private void ApplyComments(IReadOnlyList<YouTubeComment> comments)
    {
        _commentsById.Clear();
        foreach (var comment in comments)
            _commentsById[comment.Id] = comment;

        RebuildCommentTree();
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
            {
                replies = [];
                rawRepliesByParentId.Add(comment.ParentId, replies);
            }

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
                    if (!_manuallyCollapsedIds.Contains(targetReplyId))
                        _expandedCommentIds.Add(targetReplyId);
                }

                AddReply(effectiveParentId, reply);

                if (!string.IsNullOrEmpty(replyAuthorKey))
                    latestReplyByAuthor[replyAuthorKey] = reply.Id;
            }
        }
    }

    private void AddReplies(string parentId, List<YouTubeComment> replies)
    {
        if (!_repliesByParentId.TryGetValue(parentId, out var list))
        {
            list = new List<YouTubeComment>(replies.Count);
            _repliesByParentId.Add(parentId, list);
        }

        list.AddRange(replies);
    }

    private void AddReply(string parentId, YouTubeComment reply)
    {
        if (!_repliesByParentId.TryGetValue(parentId, out var list))
        {
            list = [];
            _repliesByParentId.Add(parentId, list);
        }

        list.Add(reply);
    }

    private static string? NormalizeAuthorHandle(string? authorName)
    {
        if (string.IsNullOrWhiteSpace(authorName))
            return null;

        var trimmed = authorName.Trim();
        if (trimmed.StartsWith('@'))
            trimmed = trimmed[1..];
        return trimmed.Length > 0 ? trimmed : null;
    }

    internal static string? ExtractLeadingMention(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var index = 0;
        while (index < text.Length && IsIgnorableLeadingChar(text[index]))
            index++;

        if (index >= text.Length || text[index] != '@')
            return null;

        index++;
        var start = index;
        while (index < text.Length && !IsMentionDelimiter(text[index]))
            index++;

        var end = index;
        while (end > start && text[end - 1] is ':' or ',' or ';' or ')' or ']')
            end--;

        return end > start ? text[start..end] : null;
    }

    private static bool IsIgnorableLeadingChar(char ch)
    {
        return char.IsWhiteSpace(ch) || ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u00A0';
    }

    private static bool IsMentionDelimiter(char ch)
    {
        return char.IsWhiteSpace(ch) || ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u00A0';
    }

    private int CountLoadedDescendants(string commentId)
    {
        if (!_repliesByParentId.TryGetValue(commentId, out var direct) || direct.Count == 0)
            return 0;

        var total = 0;
        var visited = new HashSet<string>(StringComparer.Ordinal) { commentId };
        var queue = new Queue<string>();
        foreach (var child in direct)
        {
            if (visited.Add(child.Id))
            {
                total++;
                queue.Enqueue(child.Id);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!_repliesByParentId.TryGetValue(current, out var children))
                continue;

            foreach (var child in children)
            {
                if (visited.Add(child.Id))
                {
                    total++;
                    queue.Enqueue(child.Id);
                }
            }
        }

        return total;
    }

    private void ClearComments()
    {
        _commentsById.Clear();
        _repliesByParentId.Clear();
        _topLevelCommentIds.Clear();
        _expandedCommentIds.Clear();
        _collapsingParentIds.Clear();
        _manuallyCollapsedIds.Clear();
        _expandedTextCommentIds.Clear();
        _loadingRepliesIds.Clear();
        _translatedTexts.Clear();
        _showingTranslationIds.Clear();
        _translatingIds.Clear();
        _likingIds.Clear();
        _translationErrors.Clear();
        _editingIds.Clear();
        _savingEditIds.Clear();
        _editErrors.Clear();
        _deletingIds.Clear();
        _deleteErrors.Clear();
        _replyingIds.Clear();
        _postingReplyIds.Clear();
        _replyDrafts.Clear();
        _replyErrors.Clear();
        _isPostingComment = false;
        _postCommentError = null;
        _paginationError = null;
        _cachedRowStates.Clear();
    }

    private void PublishVisibleState()
    {
        var status = State.Status;
        if (status is not CommentsViewStatus.List and not CommentsViewStatus.Empty)
            return;

        Publish(status, State.StatusMessage, State.IsLoadingMore);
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
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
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
        {
            var isFirstTopLevel = i == 0;
            var isLastTopLevel = i == _topLevelCommentIds.Count - 1;
            AddVisibleComment(_topLevelCommentIds[i], 0, isFirstTopLevel, isLastTopLevel, [], [], visibleNodes,
                ancestors, null);
        }

        var targetLanguage = preferences?.GetPreferences().GetEffectiveYouTubeLanguage()
                             ?? AppPreferences.DefaultYouTubeLanguage;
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
            var hasTranslated = _translatedTexts.TryGetValue(commentId, out var translatedText);
            var isTranslated = hasTranslated && _showingTranslationIds.Contains(commentId);
            var isTranslating = _translatingIds.Contains(commentId);
            var canTranslate = hasTranslated ||
                               isTranslating ||
                               CommentTranslationDetector.NeedsTranslation(comment.Text, targetLanguage);
            _translationErrors.TryGetValue(commentId, out var translationError);

            var loadedReplyCount = _repliesByParentId.TryGetValue(commentId, out var replies) ? replies.Count : 0;
            var effectiveReplyCount = Math.Max(comment.ReplyCount, loadedReplyCount);
            var loadMoreRemaining = 0;
            if (loadMoreRepliesParentId is not null &&
                _commentsById.TryGetValue(loadMoreRepliesParentId, out var loadMoreParent))
            {
                var loadedTotal = CountLoadedDescendants(loadMoreRepliesParentId);
                loadMoreRemaining = Math.Max(0, loadMoreParent.ReplyCount - loadedTotal);
            }

            string? replyToAuthorName = null;
            if (depth > 0 && ancestorCommentIds.Count > 0 &&
                _commentsById.TryGetValue(ancestorCommentIds[^1], out var parentComment))
                replyToAuthorName = parentComment.AuthorName;

            _editErrors.TryGetValue(commentId, out var editError);
            _deleteErrors.TryGetValue(commentId, out var deleteError);
            _replyDrafts.TryGetValue(commentId, out var replyDraft);
            _replyErrors.TryGetValue(commentId, out var replyError);

            var isCollapsing = false;
            if (_collapsingParentIds.Count > 0 && ancestorCommentIds.Count > 0)
            {
                for (var a = 0; a < ancestorCommentIds.Count; a++)
                {
                    if (_collapsingParentIds.Contains(ancestorCommentIds[a]))
                    {
                        isCollapsing = true;
                        break;
                    }
                }
            }

            var candidate = new CommentRowState(
                comment,
                effectiveReplyCount,
                _expandedCommentIds.Contains(commentId),
                canTranslate,
                isTranslated,
                isTranslating,
                translatedText,
                translationError,
                depth,
                isLastSibling,
                ancestorHasMoreSiblings,
                comment.HasMoreReplies,
                _loadingRepliesIds.Contains(commentId),
                loadMoreRepliesParentId,
                loadMoreRepliesParentId is not null && _loadingRepliesIds.Contains(loadMoreRepliesParentId),
                isFirstSibling,
                isLastInThread,
                currentRootId,
                comment.CanEdit,
                comment.CanDelete,
                _editingIds.Contains(commentId),
                _savingEditIds.Contains(commentId),
                editError,
                _deletingIds.Contains(commentId),
                deleteError,
                _expandedTextCommentIds.Contains(commentId),
                comment.CanReply,
                _replyingIds.Contains(commentId),
                _postingReplyIds.Contains(commentId),
                replyDraft,
                replyError,
                ancestorCommentIds,
                loadMoreRemaining,
                replyToAuthorName,
                isCollapsing);

            CommentRowState resolved;
            if (_cachedRowStates.TryGetValue(commentId, out var existing) && RowStateEquals(existing, candidate))
                resolved = existing;
            else
                resolved = candidate;

            visibleComments[index] = resolved;
            nextCache[commentId] = resolved;
            if (allUnchanged && !ReferenceEquals(previousVisible[index], resolved))
                allUnchanged = false;
        }

        _cachedRowStates = nextCache;
        return allUnchanged ? previousVisible : Array.AsReadOnly(visibleComments);
    }

    private static bool RowStateEquals(CommentRowState a, CommentRowState b)
    {
        if (ReferenceEquals(a, b))
            return true;

        return a.Comment == b.Comment &&
               a.ReplyCount == b.ReplyCount &&
               a.RepliesExpanded == b.RepliesExpanded &&
               a.CanTranslate == b.CanTranslate &&
               a.IsTranslated == b.IsTranslated &&
               a.IsTranslating == b.IsTranslating &&
               string.Equals(a.TranslatedText, b.TranslatedText, StringComparison.Ordinal) &&
               string.Equals(a.TranslationError, b.TranslationError, StringComparison.Ordinal) &&
               a.Depth == b.Depth &&
               a.IsLastSibling == b.IsLastSibling &&
               BoolSequenceEqual(a.AncestorHasMoreSiblings, b.AncestorHasMoreSiblings) &&
               a.HasMoreReplies == b.HasMoreReplies &&
               a.IsLoadingReplies == b.IsLoadingReplies &&
               string.Equals(a.LoadMoreRepliesParentId, b.LoadMoreRepliesParentId, StringComparison.Ordinal) &&
               a.IsLoadingMoreReplies == b.IsLoadingMoreReplies &&
               a.IsFirstSibling == b.IsFirstSibling &&
               a.IsLastInThread == b.IsLastInThread &&
               string.Equals(a.ThreadRootCommentId, b.ThreadRootCommentId, StringComparison.Ordinal) &&
               a.CanEdit == b.CanEdit &&
               a.CanDelete == b.CanDelete &&
               a.IsEditing == b.IsEditing &&
               a.IsSavingEdit == b.IsSavingEdit &&
               string.Equals(a.EditError, b.EditError, StringComparison.Ordinal) &&
               a.IsDeleting == b.IsDeleting &&
               string.Equals(a.DeleteError, b.DeleteError, StringComparison.Ordinal) &&
               a.IsTextExpanded == b.IsTextExpanded &&
               a.CanReply == b.CanReply &&
               a.IsReplying == b.IsReplying &&
               a.IsPostingReply == b.IsPostingReply &&
               string.Equals(a.ReplyDraft, b.ReplyDraft, StringComparison.Ordinal) &&
               string.Equals(a.ReplyError, b.ReplyError, StringComparison.Ordinal) &&
               StringSequenceEqual(a.AncestorCommentIds, b.AncestorCommentIds) &&
               a.LoadMoreRepliesRemainingCount == b.LoadMoreRepliesRemainingCount &&
               string.Equals(a.ReplyToAuthorName, b.ReplyToAuthorName, StringComparison.Ordinal) &&
               a.IsCollapsing == b.IsCollapsing;
    }

    private static bool StringSequenceEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool BoolSequenceEqual(IReadOnlyList<bool>? a, IReadOnlyList<bool>? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i])
                return false;
        return true;
    }

    private void AddVisibleComment(
        string commentId,
        int depth,
        bool isFirstSibling,
        bool isLastSibling,
        IReadOnlyList<bool> ancestorHasMoreSiblings,
        IReadOnlyList<string> ancestorCommentIds,
        List<VisibleCommentNode> visibleNodes,
        HashSet<string> ancestors,
        string? loadMoreRepliesParentId)
    {
        if (!ancestors.Add(commentId))
            return;

        visibleNodes.Add(new VisibleCommentNode(
            commentId,
            depth,
            isFirstSibling,
            isLastSibling,
            ancestorHasMoreSiblings,
            ancestorCommentIds,
            loadMoreRepliesParentId));

        if (_expandedCommentIds.Contains(commentId) &&
            _commentsById.TryGetValue(commentId, out var comment) &&
            _repliesByParentId.TryGetValue(commentId, out var replies) &&
            replies.Count > 0)
        {
            IReadOnlyList<bool> nextAncestors = depth == 0
                ? []
                : [.. ancestorHasMoreSiblings, !isLastSibling];
            IReadOnlyList<string> nextAncestorIds = [.. ancestorCommentIds, commentId];
            for (var i = 0; i < replies.Count; i++)
            {
                var isFirstReply = i == 0;
                var isLastReply = i == replies.Count - 1;
                AddVisibleComment(
                    replies[i].Id,
                    depth + 1,
                    isFirstReply,
                    isLastReply,
                    nextAncestors,
                    nextAncestorIds,
                    visibleNodes,
                    ancestors,
                    null);
            }

            if (comment.HasMoreReplies && visibleNodes.Count > 0)
            {
                var lastIndex = visibleNodes.Count - 1;
                if (visibleNodes[lastIndex].LoadMoreRepliesParentId is null)
                    visibleNodes[lastIndex] = visibleNodes[lastIndex] with { LoadMoreRepliesParentId = commentId };
            }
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

    private readonly record struct VisibleCommentNode(
        string CommentId,
        int Depth,
        bool IsFirstSibling,
        bool IsLastSibling,
        IReadOnlyList<bool> AncestorHasMoreSiblings,
        IReadOnlyList<string> AncestorCommentIds,
        string? LoadMoreRepliesParentId);
}