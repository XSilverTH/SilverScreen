using System.ComponentModel;
using System.Runtime.CompilerServices;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Posts;

namespace SilverScreen.Browsing.Posts;

public sealed record PostDetailViewState(
    string PostId,
    PostCardState? PostCard,
    bool IsLoading,
    bool IsSuccess,
    string? ErrorMessage = null,
    bool IsCommentsOpen = true)
{
    public static PostDetailViewState Empty { get; } = new(string.Empty, null, true, true);
}

public sealed class PostDetailViewModel(
    IPostService postService,
    INavigationService navigation,
    ISessionService? sessionService = null,
    INotificationService? notifications = null)
    : INotifyPropertyChanged, IPostInteractionHandler, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<PostDetailViewModel>();
    private readonly Lock _lock = new();
    private bool _disposed;
    private string? _errorMessage;
    private long _generation;
    private bool _isCommentsOpen = true;
    private bool _isLoading;
    private bool _isMutatingPoll;
    private bool _isMutatingVote;
    private bool _isSuccess = true;
    private CancellationTokenSource? _loadCts;
    private YouTubePost? _post;
    private string _postId = string.Empty;

    public PostDetailViewState State
    {
        get;
        private set
        {
            var previous = field;
            field = value;
            OnPropertyChanged();
            if (!Equals(previous.PostCard, value.PostCard))
                OnPropertyChanged(nameof(PostCard));
            StateChanged?.Invoke(this, value);
        }
    } = PostDetailViewState.Empty;

    public PostCardState? PostCard => State.PostCard;
    public Action<string>? OpenExternalLinkRequested { get; set; }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelLoadUnsafe();
        }

        PropertyChanged = null;
        StateChanged = null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Task ToggleLikeAsync(string postId)
    {
        return ExecuteMutationAsync(
            postId, false, "Sign in to like posts.",
            static p => PostMutationsHelper.ApplyOptimisticLike(p, !p.IsLiked),
            (id, original) => postService.SetLikeAsync(id, !original.IsLiked));
    }

    public Task ToggleDislikeAsync(string postId)
    {
        return ExecuteMutationAsync(
            postId, false, "Sign in to dislike posts.",
            static p => PostMutationsHelper.ApplyOptimisticDislike(p, !p.IsDisliked),
            (id, original) => postService.SetDislikeAsync(id, !original.IsDisliked));
    }

    public Task VotePollAsync(string postId, int choiceIndex)
    {
        return ExecuteMutationAsync(
            postId, true, "Sign in to vote in polls.",
            p => PostMutationsHelper.ApplyOptimisticPollVote(p, choiceIndex),
            (id, _) => postService.VotePollAsync(id, choiceIndex));
    }

    public Task UnvotePollAsync(string postId)
    {
        return ExecuteMutationAsync(
            postId, true, "Sign in to vote in polls.",
            static p => PostMutationsHelper.ApplyOptimisticPollVote(p, null),
            (id, _) => postService.UnvotePollAsync(id));
    }

    public Task AnswerQuizAsync(string postId, int choiceIndex)
    {
        return ExecuteMutationAsync(
            postId, true, "Sign in to answer quizzes.",
            p => PostMutationsHelper.ApplyOptimisticQuizAnswer(p, choiceIndex),
            (id, _) => postService.AnswerQuizAsync(id, choiceIndex));
    }

    public void OpenComments(YouTubePost post)
    {
        if (_disposed) return;
        lock (_lock)
        {
            _isCommentsOpen = !_isCommentsOpen;
        }

        PublishState();
    }

    public void OpenPost(YouTubePost post)
    {
        if (!_disposed && !string.Equals(post.Id, _postId, StringComparison.Ordinal))
            navigation.NavigateToPost(post.Id, post);
    }

    public event EventHandler<PostDetailViewState>? StateChanged;

    public void OpenExternalLink(string url)
    {
        if (!string.IsNullOrWhiteSpace(url))
            OpenExternalLinkRequested?.Invoke(url);
    }

    public Task LoadAsync(string postId, YouTubePost? initialPost = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postId);

        lock (_lock)
        {
            if (_disposed) return Task.CompletedTask;

            _postId = postId.Trim();
            if (initialPost is not null)
            {
                _post = initialPost;
                _isLoading = false;
                _isSuccess = true;
                _errorMessage = null;
            }
        }

        if (initialPost is not null)
        {
            PublishState();
            return Task.CompletedTask;
        }

        return RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        string postId;
        long generation;
        CancellationToken ct;

        lock (_lock)
        {
            if (_disposed || string.IsNullOrWhiteSpace(_postId))
                return;

            CancelLoadUnsafe();
            generation = ++_generation;
            postId = _postId;
            _isLoading = _post is null;
            _errorMessage = null;
            _loadCts = new CancellationTokenSource();
            ct = _loadCts.Token;
        }

        PublishState();

        YouTubePostResult result;
        try
        {
            result = await postService.GetPostAsync(postId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Unexpected failure loading standalone post");
            result = YouTubePostResult.Failed("Could not load this post. Try again in a moment.");
        }

        lock (_lock)
        {
            if (_disposed || generation != _generation)
                return;

            _isLoading = false;
            if (result is { IsSuccess: true, Post: { } loaded })
            {
                _post = loaded;
                _isSuccess = true;
                _errorMessage = null;
            }
            else if (_post is null)
            {
                _isSuccess = false;
                _errorMessage = result.StatusMessage ?? "Could not load this post.";
            }
            else
            {
                notifications?.ShowToast(result.StatusMessage ?? "Could not refresh post.");
            }
        }

        PublishState();
    }

    public void SetCommentsOpen(bool open)
    {
        lock (_lock)
        {
            if (_disposed || _isCommentsOpen == open) return;
            _isCommentsOpen = open;
        }

        PublishState();
    }

    private async Task ExecuteMutationAsync(
        string postId,
        bool isPoll,
        string signedOutToast,
        Func<YouTubePost, YouTubePost> applyOptimistic,
        Func<string, YouTubePost, Task<YouTubePostActionResult>> execute)
    {
        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
        {
            notifications?.ShowToast(signedOutToast);
            return;
        }

        YouTubePost original;
        long generation;
        lock (_lock)
        {
            var isBusy = isPoll ? _isMutatingPoll : _isMutatingVote;
            if (_disposed || isBusy || _post is null ||
                !string.Equals(_post.Id, postId, StringComparison.Ordinal))
                return;

            if (isPoll) _isMutatingPoll = true;
            else _isMutatingVote = true;

            original = _post;
            generation = _generation;
            _post = applyOptimistic(original);
        }

        PublishState();

        var result = await execute(postId, original).ConfigureAwait(false);
        lock (_lock)
        {
            if (isPoll) _isMutatingPoll = false;
            else _isMutatingVote = false;

            if (_disposed || generation != _generation)
                return;

            if (result is { IsSuccess: true, UpdatedPost: { } updated })
                _post = updated;
            else if (!result.IsSuccess)
                _post = original;
        }

        PublishState();
        if (!result.IsSuccess && !string.IsNullOrWhiteSpace(result.ErrorMessage))
            notifications?.ShowToast(result.ErrorMessage);
    }

    private void PublishState()
    {
        PostDetailViewState next;
        lock (_lock)
        {
            var card = _post is null
                ? null
                : new PostCardState(_post, _isMutatingVote, _isMutatingPoll,
                    true, false, _isCommentsOpen);
            next = new PostDetailViewState(_postId, card, _isLoading, _isSuccess, _errorMessage, _isCommentsOpen);
        }

        State = next;
    }

    private void CancelLoadUnsafe()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}