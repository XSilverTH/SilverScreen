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

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelLoad();
        PropertyChanged = null;
        StateChanged = null;
        ClearComments();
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
            if (_disposed ||
                string.IsNullOrWhiteSpace(commentId) ||
                !_commentsById.TryGetValue(commentId, out var comment) ||
                !comment.CanReply ||
                GetStateOrDefault(commentId)?.IsDeleting == true)
                return;

            var state = GetOrCreateState(commentId);
            state.IsReplying = true;
            state.ReplyError = null;
            if (state.ReplyDraft is null &&
                !string.IsNullOrWhiteSpace(comment.ParentId) &&
                !string.IsNullOrWhiteSpace(comment.AuthorName))
            {
                var mention = comment.AuthorName.StartsWith('@')
                    ? comment.AuthorName
                    : $"@{comment.AuthorName}";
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
                !_commentsById.TryGetValue(commentId, out var target) ||
                !target.CanReply)
                return false;

            var state = GetOrCreateState(commentId);
            if (state.IsPostingReply || state.IsDeleting)
                return false;

            state.IsPostingReply = true;
            state.ReplyError = null;
            state.ReplyDraft = trimmedText;
            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        var (canceled, result) = await RunGuardedAsync(
            generation,
            videoId,
            () => _comments.PostReplyAsync(commentId, trimmedText),
            () => ClearFlagLocked(commentId, static s => s.IsPostingReply = false),
            static () => new YouTubeCommentPostResult(false, ErrorMessage: "Could not post reply. Try again shortly."),
            "Failed to post reply to comment {CommentId}",
            commentId).ConfigureAwait(false);
        if (canceled)
            return false;

        lock (_loadGate)
        {
            ClearFlagLocked(commentId, static s => s.IsPostingReply = false);
            if (!IsCurrentGenerationLocked(generation, videoId))
                return false;

            if (result is { IsSuccess: true, Comment: { } posted })
            {
                var reply = ResolvePostedAuthor(posted, authorName, authorAvatarUrl, "You") with
                {
                    ParentId = commentId
                };

                var alreadyExists = _commentsById.ContainsKey(reply.Id);
                _commentsById[reply.Id] = reply;
                if (!alreadyExists)
                {
                    AddReply(commentId, reply);
                    if (_commentsById.TryGetValue(commentId, out var parent))
                        _commentsById[commentId] = parent with { ReplyCount = parent.ReplyCount + 1 };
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
                GetStateOrDefault(commentId)?.IsDeleting == true)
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
                !_commentsById.TryGetValue(commentId, out var original) ||
                !original.CanEdit)
                return false;

            var state = GetOrCreateState(commentId);
            if (state.IsSavingEdit || state.IsDeleting)
                return false;

            state.IsSavingEdit = true;
            state.EditError = null;
            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        var (canceled, result) = await RunGuardedAsync(
            generation,
            videoId,
            () => _comments.UpdateCommentAsync(commentId, trimmedText),
            () => ClearFlagLocked(commentId, static s => s.IsSavingEdit = false),
            static () => new YouTubeCommentPostResult(false, ErrorMessage: "Could not update comment. Try again shortly."),
            "Failed to update comment {CommentId}",
            commentId).ConfigureAwait(false);
        if (canceled)
            return false;

        lock (_loadGate)
        {
            ClearFlagLocked(commentId, static s => s.IsSavingEdit = false);
            if (!IsCurrentGenerationLocked(generation, videoId))
                return false;

            if (result is { IsSuccess: true, Comment: { } updated })
            {
                if (_commentsById.TryGetValue(commentId, out var current))
                    _commentsById[commentId] = ResolvePostedAuthor(updated, current.AuthorName, current.AuthorAvatarUrl,
                        current.AuthorName) with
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
                !_commentsById.TryGetValue(commentId, out var comment) ||
                !comment.CanDelete)
                return false;

            var state = GetOrCreateState(commentId);
            if (state.IsDeleting)
                return false;

            state.IsDeleting = true;
            state.DeleteError = null;
            PublishVisibleState();
            generation = _loadGeneration;
            videoId = _videoId;
        }

        var (canceled, result) = await RunGuardedAsync(
            generation,
            videoId,
            () => _comments.DeleteCommentAsync(commentId),
            () => ClearFlagLocked(commentId, static s => s.IsDeleting = false),
            static () => new YouTubeCommentActionResult(false, "Could not delete comment. Try again shortly."),
            "Failed to delete comment {CommentId}",
            commentId).ConfigureAwait(false);
        if (canceled)
            return false;

        lock (_loadGate)
        {
            ClearFlagLocked(commentId, static s => s.IsDeleting = false);
            if (!IsCurrentGenerationLocked(generation, videoId))
                return false;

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
            _collapsingParentIds.Remove(id);
            _nodeStates.Remove(id);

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

    public void SetSortSelection(uint selected) =>
        SetSort(selected == 1 ? YouTubeCommentSort.Newest : YouTubeCommentSort.Top);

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
            if (_disposed || string.IsNullOrWhiteSpace(commentId))
                return;

            if (GetStateOrDefault(commentId) is not { RepliesExpanded: true } state ||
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

    public async Task LoadMoreRepliesAsync(string parentCommentId)
    {
        long generation;
        string? videoId;
        lock (_loadGate)
        {
            if (_disposed || _videoId is null || !_commentsById.TryGetValue(parentCommentId, out var parent) ||
                !parent.HasMoreReplies)
                return;

            var state = GetOrCreateState(parentCommentId);
            if (state.IsLoadingReplies)
                return;

            state.RepliesExpanded = true;
            state.IsLoadingReplies = true;
            generation = _loadGeneration;
            videoId = _videoId;
            PublishVisibleState();
        }

        var (canceled, result) = await RunGuardedAsync(
            generation,
            videoId,
            () => _comments.LoadRepliesAsync(parentCommentId),
            () => ClearFlagLocked(parentCommentId, static s => s.IsLoadingReplies = false),
            static () => new YouTubeCommentsResult([], false, "Could not load replies."),
            "Failed to load replies for comment {CommentId}",
            parentCommentId).ConfigureAwait(false);
        if (canceled)
            return;

        lock (_loadGate)
        {
            ClearFlagLocked(parentCommentId, static s => s.IsLoadingReplies = false);
            if (!IsCurrentGenerationLocked(generation, videoId))
                return;

            if (result.IsSuccess)
                MergeComments(result.Comments);
            else if (!_repliesByParentId.TryGetValue(parentCommentId, out var existing) || existing.Count == 0)
                ClearFlagLocked(parentCommentId, static s => s.RepliesExpanded = false);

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

            var state = GetOrCreateState(commentId);
            if (state.IsTranslating)
                return;

            if (state.TranslatedText is not null)
            {
                state.ShowingTranslation = !state.ShowingTranslation;
                state.TranslationError = null;
                PublishVisibleState();
                return;
            }

            state.IsTranslating = true;
            state.TranslationError = null;
            generation = _loadGeneration;
            videoId = _videoId;
        }

        PublishVisibleState();

        var targetLanguage = preferences?.GetPreferences().GetEffectiveYouTubeLanguage()
                             ?? AppPreferences.DefaultYouTubeLanguage;
        var (canceled, result) = await RunGuardedAsync(
            generation,
            videoId,
            () => _comments.TranslateCommentAsync(commentId, comment.Text, targetLanguage),
            () => ClearFlagLocked(commentId, static s => s.IsTranslating = false),
            static () => new YouTubeCommentTranslationResult(false, ErrorMessage: "Could not translate comment."),
            "Failed to translate comment {CommentId}",
            commentId,
            publishOnCancel: false).ConfigureAwait(false);
        if (canceled)
            return;

        lock (_loadGate)
        {
            ClearFlagLocked(commentId, static s => s.IsTranslating = false);
            if (!IsCurrentGenerationLocked(generation, videoId))
                return;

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
            if (_disposed || !_commentsById.TryGetValue(commentId, out original!) || !original.CanLike)
                return;

            var state = GetOrCreateState(commentId);
            if (state.IsLiking)
                return;

            targetLiked = !original.IsLiked;
            state.IsLiking = true;
            generation = _loadGeneration;
            videoId = _videoId;

            _commentsById[commentId] = original with
            {
                IsLiked = targetLiked,
                LikeCount = Math.Max(0, original.LikeCount + (targetLiked ? 1 : -1))
            };
        }

        PublishVisibleState();

        var (canceled, success) = await RunGuardedAsync(
            generation,
            videoId,
            () => _comments.SetCommentLikeAsync(commentId, targetLiked),
            () => ClearFlagLocked(commentId, static s => s.IsLiking = false),
            static () => false,
            "Failed to toggle like for comment {CommentId}",
            commentId,
            publishOnCancel: false).ConfigureAwait(false);
        if (canceled)
            return;

        var shouldShowNotification = false;
        lock (_loadGate)
        {
            ClearFlagLocked(commentId, static s => s.IsLiking = false);
            if (!IsCurrentGenerationLocked(generation, videoId))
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
                    var targetState = GetOrCreateState(targetReplyId);
                    if (!targetState.ManuallyCollapsed)
                        targetState.RepliesExpanded = true;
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
        while (index < text.Length && IsIgnorableWhitespaceOrZeroWidth(text[index]))
            index++;

        if (index >= text.Length || text[index] != '@')
            return null;

        index++;
        var start = index;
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
        _collapsingParentIds.Clear();
        _nodeStates.Clear();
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
            var state = GetStateOrDefault(commentId);
            var translatedText = state?.TranslatedText;
            var hasTranslated = translatedText is not null;
            var isTranslated = hasTranslated && state!.ShowingTranslation;
            var isTranslating = state?.IsTranslating == true;
            var canTranslate = hasTranslated ||
                               isTranslating ||
                               CommentTranslationDetector.NeedsTranslation(comment.Text, targetLanguage);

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
                state?.RepliesExpanded == true,
                canTranslate,
                isTranslated,
                isTranslating,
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
               ListEqual(a.AncestorHasMoreSiblings, b.AncestorHasMoreSiblings, EqualityComparer<bool>.Default) &&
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
               ListEqual(a.AncestorCommentIds, b.AncestorCommentIds, StringComparer.Ordinal) &&
               a.LoadMoreRepliesRemainingCount == b.LoadMoreRepliesRemainingCount &&
               string.Equals(a.ReplyToAuthorName, b.ReplyToAuthorName, StringComparison.Ordinal) &&
               a.IsCollapsing == b.IsCollapsing;
    }

    private static bool ListEqual<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b, IEqualityComparer<T> comparer)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
            if (!comparer.Equals(a[i], b[i]))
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

        if (GetStateOrDefault(commentId)?.RepliesExpanded == true &&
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

    private CommentNodeState? GetStateOrDefault(string commentId) =>
        _nodeStates.GetValueOrDefault(commentId);

    private CommentNodeState GetOrCreateState(string commentId) =>
        _nodeStates.TryGetValue(commentId, out var state) ? state : _nodeStates[commentId] = new CommentNodeState();

    private void ClearFlagLocked(string commentId, Action<CommentNodeState> clear)
    {
        if (_nodeStates.TryGetValue(commentId, out var state))
            clear(state);
    }

    private bool IsCurrentGenerationLocked(long generation, string? videoId) =>
        !_disposed && generation == _loadGeneration &&
        string.Equals(_videoId, videoId, StringComparison.Ordinal);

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
        public bool RepliesExpanded;
        public bool ManuallyCollapsed;
        public bool TextExpanded;
        public bool IsLoadingReplies;
        public bool IsTranslating;
        public bool ShowingTranslation;
        public string? TranslatedText;
        public string? TranslationError;
        public bool IsLiking;
        public bool IsEditing;
        public bool IsSavingEdit;
        public string? EditError;
        public bool IsDeleting;
        public string? DeleteError;
        public bool IsReplying;
        public bool IsPostingReply;
        public string? ReplyDraft;
        public string? ReplyError;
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