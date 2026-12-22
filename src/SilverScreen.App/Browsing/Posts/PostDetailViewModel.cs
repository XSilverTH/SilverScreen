using System.ComponentModel;
using System.Runtime.CompilerServices;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Shell.Navigation;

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

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<PostDetailViewState>? StateChanged;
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
            CancelLoadUnsafe();
        }

        PropertyChanged = null;
        StateChanged = null;
    }

    public Task LoadAsync(string postId, YouTubePost? initialPost = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postId);

        lock (_lock)
        {
            if (_disposed)
                return Task.CompletedTask;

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

    public async Task ToggleLikeAsync(string postId)
    {
        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
        {
            notifications?.ShowToast("Sign in to like posts.");
            return;
        }

        YouTubePost original;
        bool targetLike;
        long generation;
        lock (_lock)
        {
            if (_disposed || _isMutatingVote || _post is null ||
                !string.Equals(_post.Id, postId, StringComparison.Ordinal))
                return;

            _isMutatingVote = true;
            original = _post;
            targetLike = !original.IsLiked;
            generation = _generation;
            _post = PostMutationsHelper.ApplyOptimisticLike(original, targetLike);
        }

        PublishState();

        var result = await postService.SetLikeAsync(postId, targetLike).ConfigureAwait(false);
        FinishVoteMutation(generation, original, result);
    }

    public async Task ToggleDislikeAsync(string postId)
    {
        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
        {
            notifications?.ShowToast("Sign in to dislike posts.");
            return;
        }

        YouTubePost original;
        bool targetDislike;
        long generation;
        lock (_lock)
        {
            if (_disposed || _isMutatingVote || _post is null ||
                !string.Equals(_post.Id, postId, StringComparison.Ordinal))
                return;

            _isMutatingVote = true;
            original = _post;
            targetDislike = !original.IsDisliked;
            generation = _generation;
            _post = PostMutationsHelper.ApplyOptimisticDislike(original, targetDislike);
        }

        PublishState();

        var result = await postService.SetDislikeAsync(postId, targetDislike).ConfigureAwait(false);
        FinishVoteMutation(generation, original, result);
    }

    public async Task VotePollAsync(string postId, int choiceIndex)
    {
        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
        {
            notifications?.ShowToast("Sign in to vote in polls.");
            return;
        }

        YouTubePost original;
        long generation;
        lock (_lock)
        {
            if (_disposed || _isMutatingPoll || _post is null ||
                !string.Equals(_post.Id, postId, StringComparison.Ordinal))
                return;

            _isMutatingPoll = true;
            original = _post;
            generation = _generation;
            _post = PostMutationsHelper.ApplyOptimisticPollVote(original, choiceIndex);
        }

        PublishState();

        var result = await postService.VotePollAsync(postId, choiceIndex).ConfigureAwait(false);
        FinishPollMutation(generation, original, result);
    }

    public async Task UnvotePollAsync(string postId)
    {
        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
        {
            notifications?.ShowToast("Sign in to vote in polls.");
            return;
        }

        YouTubePost original;
        long generation;
        lock (_lock)
        {
            if (_disposed || _isMutatingPoll || _post is null ||
                !string.Equals(_post.Id, postId, StringComparison.Ordinal))
                return;

            _isMutatingPoll = true;
            original = _post;
            generation = _generation;
            _post = PostMutationsHelper.ApplyOptimisticPollVote(original, null);
        }

        PublishState();

        var result = await postService.UnvotePollAsync(postId).ConfigureAwait(false);
        FinishPollMutation(generation, original, result);
    }

    public async Task AnswerQuizAsync(string postId, int choiceIndex)
    {
        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
        {
            notifications?.ShowToast("Sign in to answer quizzes.");
            return;
        }

        YouTubePost original;
        long generation;
        lock (_lock)
        {
            if (_disposed || _isMutatingPoll || _post is null ||
                !string.Equals(_post.Id, postId, StringComparison.Ordinal))
                return;

            _isMutatingPoll = true;
            original = _post;
            generation = _generation;
            _post = PostMutationsHelper.ApplyOptimisticQuizAnswer(original, choiceIndex);
        }

        PublishState();

        var result = await postService.AnswerQuizAsync(postId, choiceIndex).ConfigureAwait(false);
        FinishPollMutation(generation, original, result);
    }

    public void OpenComments(YouTubePost post)
    {
        if (_disposed)
            return;

        lock (_lock)
        {
            _isCommentsOpen = !_isCommentsOpen;
        }

        PublishState();
    }

    public void SetCommentsOpen(bool open)
    {
        lock (_lock)
        {
            if (_disposed || _isCommentsOpen == open)
                return;

            _isCommentsOpen = open;
        }

        PublishState();
    }

    public void OpenPost(YouTubePost post)
    {
        if (_disposed || string.Equals(post.Id, _postId, StringComparison.Ordinal))
            return;

        navigation.NavigateToPost(post.Id, post);
    }

    private void FinishVoteMutation(long generation, YouTubePost original, YouTubePostActionResult result)
    {
        lock (_lock)
        {
            _isMutatingVote = false;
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

    private void FinishPollMutation(long generation, YouTubePost original, YouTubePostActionResult result)
    {
        lock (_lock)
        {
            _isMutatingPoll = false;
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
                : new PostCardState(
                    _post,
                    _isMutatingVote,
                    _isMutatingPoll,
                    IsDetailView: true,
                    IsOnAuthorChannel: false,
                    IsCommentsOpen: _isCommentsOpen);

            next = new PostDetailViewState(
                _postId,
                card,
                _isLoading,
                _isSuccess,
                _errorMessage,
                _isCommentsOpen);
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
