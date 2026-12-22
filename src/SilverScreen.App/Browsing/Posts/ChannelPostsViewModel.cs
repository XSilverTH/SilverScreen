using System.ComponentModel;
using System.Runtime.CompilerServices;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Shell.Navigation;

namespace SilverScreen.Browsing.Posts;

public sealed record ChannelPostsViewState(
    string? ChannelUrl,
    IReadOnlyList<PostCardState> Posts,
    bool IsLoading,
    bool IsLoadingMore,
    bool HasMore,
    bool IsSuccess,
    string? StatusMessage = null,
    string? PaginationError = null,
    string? ActiveCommentsPostId = null)
{
    public static ChannelPostsViewState Empty { get; } = new(null, [], false, false, false, true);
}

public sealed record ChannelPostsSnapshot(
    string? ChannelUrl,
    IReadOnlyList<YouTubePost> Posts,
    string? NextContinuationToken,
    bool HasLoaded,
    bool IsSuccess,
    string? StatusMessage);

public sealed class ChannelPostsViewModel
    : INotifyPropertyChanged, IPostInteractionHandler, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<ChannelPostsViewModel>();
    private readonly IPostService _postService;
    private readonly INavigationService _navigation;
    private readonly ISessionService? _sessionService;
    private readonly INotificationService? _notifications;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _mutatingPollPostIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _mutatingVotePostIds = new(StringComparer.Ordinal);
    private readonly List<YouTubePost> _posts = [];
    private string? _activeCommentsPostId;
    private string? _channelUrl;
    private bool _disposed;
    private long _generation;
    private bool _hasLoaded;
    private bool _isLoading;
    private bool _isLoadingMore;
    private bool _isSuccess = true;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _loadMoreCts;
    private string? _nextContinuationToken;
    private string? _paginationError;
    private string? _statusMessage;

    public ChannelPostsViewModel(
        IPostService postService,
        INavigationService navigation,
        ISessionService? sessionService = null,
        INotificationService? notifications = null)
    {
        _postService = postService ?? throw new ArgumentNullException(nameof(postService));
        _navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
        _sessionService = sessionService;
        _notifications = notifications;
        _postService.PostUpdated += OnExternalPostUpdated;
    }

    public ChannelPostsViewState State
    {
        get;
        private set
        {
            field = value;
            OnPropertyChanged();
            StateChanged?.Invoke(this, value);
        }
    } = ChannelPostsViewState.Empty;

    public bool IsBusy => State.IsLoading || State.IsLoadingMore;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<ChannelPostsViewState>? StateChanged;
    public Action<string>? OpenExternalLinkRequested { get; set; }

    public void OpenExternalLink(string url)
    {
        if (!string.IsNullOrWhiteSpace(url))
            OpenExternalLinkRequested?.Invoke(url);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            CancelAllUnsafe();
        }

        _postService.PostUpdated -= OnExternalPostUpdated;
        PropertyChanged = null;
        StateChanged = null;
    }

    private void OnExternalPostUpdated(object? sender, YouTubePost updated)
    {
        var changed = false;
        lock (_lock)
        {
            if (_disposed)
                return;

            var index = FindPostIndexUnsafe(updated.Id);
            if (index >= 0 && !_mutatingVotePostIds.Contains(updated.Id) && !_mutatingPollPostIds.Contains(updated.Id))
            {
                _posts[index] = updated;
                changed = true;
            }
        }

        if (changed)
            PublishState();
    }

    public void ResetForChannel(string? channelUrl)
    {
        lock (_lock)
        {
            if (_disposed || string.Equals(_channelUrl, channelUrl, StringComparison.Ordinal))
                return;

            CancelAllUnsafe();
            _generation++;
            _channelUrl = channelUrl;
            _activeCommentsPostId = null;
            _posts.Clear();
            _nextContinuationToken = null;
            _hasLoaded = false;
            _isLoading = false;
            _isLoadingMore = false;
            _isSuccess = true;
            _statusMessage = null;
            _paginationError = null;
            _mutatingVotePostIds.Clear();
            _mutatingPollPostIds.Clear();
        }

        PublishState();
    }

    public Task EnsureLoadedAsync(string channelUrl)
    {
        if (string.IsNullOrWhiteSpace(channelUrl))
            return Task.CompletedTask;

        lock (_lock)
        {
            if (_disposed)
                return Task.CompletedTask;

            if (string.Equals(_channelUrl, channelUrl, StringComparison.Ordinal) &&
                (_hasLoaded || _isLoading))
                return Task.CompletedTask;
        }

        return LoadFirstPageAsync(channelUrl);
    }

    public Task RefreshAsync()
    {
        string? url;
        lock (_lock)
        {
            if (_disposed || string.IsNullOrWhiteSpace(_channelUrl))
                return Task.CompletedTask;
            url = _channelUrl;
        }

        return LoadFirstPageAsync(url);
    }

    public async Task LoadMoreAsync()
    {
        string? url;
        string? token;
        long generation;
        CancellationToken ct;

        lock (_lock)
        {
            if (_disposed || _isLoading || _isLoadingMore ||
                string.IsNullOrWhiteSpace(_channelUrl) ||
                string.IsNullOrWhiteSpace(_nextContinuationToken))
                return;

            url = _channelUrl;
            token = _nextContinuationToken;
            generation = _generation;
            _isLoadingMore = true;
            _paginationError = null;
            _loadMoreCts?.Cancel();
            _loadMoreCts?.Dispose();
            _loadMoreCts = new CancellationTokenSource();
            ct = _loadMoreCts.Token;
        }

        PublishState();

        YouTubePostsPage page;
        try
        {
            page = await _postService.GetChannelPostsAsync(url, token, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Unexpected failure loading more channel posts");
            page = YouTubePostsPage.Failed("Could not load more posts.");
        }

        lock (_lock)
        {
            if (_disposed || generation != _generation)
                return;

            _isLoadingMore = false;
            if (page.IsSuccess)
            {
                var existing = new HashSet<string>(_posts.Select(static p => p.Id), StringComparer.Ordinal);
                foreach (var post in page.Posts)
                    if (existing.Add(post.Id))
                        _posts.Add(post);

                _nextContinuationToken = page.NextContinuationToken;
                _paginationError = null;
            }
            else
            {
                _paginationError = page.StatusMessage ?? "Could not load more posts.";
            }
        }

        PublishState();
    }

    public ChannelPostsSnapshot CaptureSnapshot()
    {
        lock (_lock)
        {
            return new ChannelPostsSnapshot(
                _channelUrl,
                [.. _posts],
                _nextContinuationToken,
                _hasLoaded,
                _isSuccess,
                _statusMessage);
        }
    }

    public void RestoreSnapshot(ChannelPostsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_lock)
        {
            if (_disposed)
                return;

            CancelAllUnsafe();
            _generation++;
            _channelUrl = snapshot.ChannelUrl;
            _posts.Clear();
            _posts.AddRange(snapshot.Posts);
            _nextContinuationToken = snapshot.NextContinuationToken;
            _hasLoaded = snapshot.HasLoaded;
            _isLoading = false;
            _isLoadingMore = false;
            _isSuccess = snapshot.IsSuccess;
            _statusMessage = snapshot.StatusMessage;
            _paginationError = null;
            _mutatingVotePostIds.Clear();
            _mutatingPollPostIds.Clear();
        }

        PublishState();
    }

    public async Task ToggleLikeAsync(string postId)
    {
        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
        {
            _notifications?.ShowToast("Sign in to like posts.");
            return;
        }

        YouTubePost original;
        bool targetLike;
        long generation;
        lock (_lock)
        {
            if (_disposed || !_mutatingVotePostIds.Add(postId))
                return;

            var index = FindPostIndexUnsafe(postId);
            if (index < 0)
            {
                _mutatingVotePostIds.Remove(postId);
                return;
            }

            original = _posts[index];
            targetLike = !original.IsLiked;
            generation = _generation;
            _posts[index] = PostMutationsHelper.ApplyOptimisticLike(original, targetLike);
        }

        PublishState();

        var result = await _postService.SetLikeAsync(postId, targetLike).ConfigureAwait(false);
        FinishVoteMutation(postId, generation, original, result);
    }

    public async Task ToggleDislikeAsync(string postId)
    {
        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
        {
            _notifications?.ShowToast("Sign in to dislike posts.");
            return;
        }

        YouTubePost original;
        bool targetDislike;
        long generation;
        lock (_lock)
        {
            if (_disposed || !_mutatingVotePostIds.Add(postId))
                return;

            var index = FindPostIndexUnsafe(postId);
            if (index < 0)
            {
                _mutatingVotePostIds.Remove(postId);
                return;
            }

            original = _posts[index];
            targetDislike = !original.IsDisliked;
            generation = _generation;
            _posts[index] = PostMutationsHelper.ApplyOptimisticDislike(original, targetDislike);
        }

        PublishState();

        var result = await _postService.SetDislikeAsync(postId, targetDislike).ConfigureAwait(false);
        FinishVoteMutation(postId, generation, original, result);
    }

    public async Task VotePollAsync(string postId, int choiceIndex)
    {
        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
        {
            _notifications?.ShowToast("Sign in to vote in polls.");
            return;
        }

        YouTubePost original;
        long generation;
        lock (_lock)
        {
            if (_disposed || !_mutatingPollPostIds.Add(postId))
                return;

            var index = FindPostIndexUnsafe(postId);
            if (index < 0)
            {
                _mutatingPollPostIds.Remove(postId);
                return;
            }

            original = _posts[index];
            generation = _generation;
            _posts[index] = PostMutationsHelper.ApplyOptimisticPollVote(original, choiceIndex);
        }

        PublishState();

        var result = await _postService.VotePollAsync(postId, choiceIndex).ConfigureAwait(false);
        FinishPollMutation(postId, generation, original, result);
    }

    public async Task UnvotePollAsync(string postId)
    {
        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
        {
            _notifications?.ShowToast("Sign in to vote in polls.");
            return;
        }

        YouTubePost original;
        long generation;
        lock (_lock)
        {
            if (_disposed || !_mutatingPollPostIds.Add(postId))
                return;

            var index = FindPostIndexUnsafe(postId);
            if (index < 0)
            {
                _mutatingPollPostIds.Remove(postId);
                return;
            }

            original = _posts[index];
            generation = _generation;
            _posts[index] = PostMutationsHelper.ApplyOptimisticPollVote(original, null);
        }

        PublishState();

        var result = await _postService.UnvotePollAsync(postId).ConfigureAwait(false);
        FinishPollMutation(postId, generation, original, result);
    }

    public async Task AnswerQuizAsync(string postId, int choiceIndex)
    {
        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
        {
            _notifications?.ShowToast("Sign in to answer quizzes.");
            return;
        }

        YouTubePost original;
        long generation;
        lock (_lock)
        {
            if (_disposed || !_mutatingPollPostIds.Add(postId))
                return;

            var index = FindPostIndexUnsafe(postId);
            if (index < 0)
            {
                _mutatingPollPostIds.Remove(postId);
                return;
            }

            original = _posts[index];
            generation = _generation;
            _posts[index] = PostMutationsHelper.ApplyOptimisticQuizAnswer(original, choiceIndex);
        }

        PublishState();

        var result = await _postService.AnswerQuizAsync(postId, choiceIndex).ConfigureAwait(false);
        FinishPollMutation(postId, generation, original, result);
    }

    public void OpenComments(YouTubePost post)
    {
        if (_disposed)
            return;

        lock (_lock)
        {
            _activeCommentsPostId = string.Equals(_activeCommentsPostId, post.Id, StringComparison.Ordinal)
                ? null
                : post.Id;
        }

        PublishState();
    }

    public void CloseComments()
    {
        lock (_lock)
        {
            if (_disposed || _activeCommentsPostId is null)
                return;

            _activeCommentsPostId = null;
        }

        PublishState();
    }

    public void OpenPost(YouTubePost post)
    {
        if (_disposed)
            return;

        _navigation.NavigateToPost(post.Id, post);
    }

    private async Task LoadFirstPageAsync(string channelUrl)
    {
        long generation;
        CancellationToken ct;

        lock (_lock)
        {
            if (_disposed)
                return;

            CancelAllUnsafe();
            generation = ++_generation;
            _channelUrl = channelUrl;
            _isLoading = true;
            _isLoadingMore = false;
            _paginationError = null;
            _statusMessage = null;
            _nextContinuationToken = null;
            _loadCts = new CancellationTokenSource();
            ct = _loadCts.Token;
        }

        PublishState();

        YouTubePostsPage page;
        try
        {
            page = await _postService.GetChannelPostsAsync(channelUrl, null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Unexpected failure loading channel posts");
            page = YouTubePostsPage.Failed("Could not load channel posts.");
        }

        lock (_lock)
        {
            if (_disposed || generation != _generation)
                return;

            _isLoading = false;
            _hasLoaded = true;
            _isSuccess = page.IsSuccess;
            _statusMessage = page.StatusMessage;
            _posts.Clear();
            if (page.IsSuccess)
            {
                _posts.AddRange(page.Posts);
                _nextContinuationToken = page.NextContinuationToken;
            }
            else
            {
                _nextContinuationToken = null;
            }
        }

        PublishState();
    }

    private void FinishVoteMutation(
        string postId,
        long generation,
        YouTubePost original,
        YouTubePostActionResult result)
    {
        lock (_lock)
        {
            _mutatingVotePostIds.Remove(postId);
            if (_disposed || generation != _generation)
                return;

            var index = FindPostIndexUnsafe(postId);
            if (index >= 0)
            {
                if (result is { IsSuccess: true, UpdatedPost: { } updated })
                    _posts[index] = updated;
                else if (!result.IsSuccess)
                    _posts[index] = original;
            }
        }

        PublishState();

        if (!result.IsSuccess && !string.IsNullOrWhiteSpace(result.ErrorMessage))
            _notifications?.ShowToast(result.ErrorMessage);
    }

    private void FinishPollMutation(
        string postId,
        long generation,
        YouTubePost original,
        YouTubePostActionResult result)
    {
        lock (_lock)
        {
            _mutatingPollPostIds.Remove(postId);
            if (_disposed || generation != _generation)
                return;

            var index = FindPostIndexUnsafe(postId);
            if (index >= 0)
            {
                if (result is { IsSuccess: true, UpdatedPost: { } updated })
                    _posts[index] = updated;
                else if (!result.IsSuccess)
                    _posts[index] = original;
            }
        }

        PublishState();

        if (!result.IsSuccess && !string.IsNullOrWhiteSpace(result.ErrorMessage))
            _notifications?.ShowToast(result.ErrorMessage);
    }

    private int FindPostIndexUnsafe(string postId)
    {
        for (var i = 0; i < _posts.Count; i++)
            if (string.Equals(_posts[i].Id, postId, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private void PublishState()
    {
        ChannelPostsViewState next;
        lock (_lock)
        {
            var items = new PostCardState[_posts.Count];
            for (var i = 0; i < _posts.Count; i++)
            {
                var post = _posts[i];
                items[i] = new PostCardState(
                    post,
                    _mutatingVotePostIds.Contains(post.Id),
                    _mutatingPollPostIds.Contains(post.Id),
                    IsDetailView: false,
                    IsOnAuthorChannel: true,
                    IsCommentsOpen: string.Equals(_activeCommentsPostId, post.Id, StringComparison.Ordinal));
            }

            next = new ChannelPostsViewState(
                _channelUrl,
                items,
                _isLoading,
                _isLoadingMore,
                !string.IsNullOrWhiteSpace(_nextContinuationToken),
                _isSuccess,
                _statusMessage,
                _paginationError,
                _activeCommentsPostId);
        }

        State = next;
    }

    private void CancelAllUnsafe()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _loadMoreCts?.Cancel();
        _loadMoreCts?.Dispose();
        _loadMoreCts = null;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
