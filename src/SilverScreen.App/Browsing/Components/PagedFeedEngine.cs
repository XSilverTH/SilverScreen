using Serilog;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Components;

public enum FeedAuthenticationStatus
{
    None,
    Required,
    Rejected
}

public sealed record FeedPageResult(
    IReadOnlyList<VideoSummary> Videos,
    string? ContinuationToken = null,
    bool IsSuccess = true,
    string? StatusMessage = null,
    bool ClearExistingOnFailure = false,
    FeedAuthenticationStatus AuthenticationStatus = FeedAuthenticationStatus.None)
{
    public static FeedPageResult Empty { get; } = new([]);

    public static FeedPageResult Failed(
        string message, bool clearExisting = false,
        FeedAuthenticationStatus authenticationStatus = FeedAuthenticationStatus.None)
    {
        return new FeedPageResult([], null, false, message, clearExisting, authenticationStatus);
    }
}

public delegate Task<FeedPageResult> FeedPageFetcher(string? continuationToken, int count,
    CancellationToken cancellationToken);

public delegate VideoListStatus FeedStatusMapper(FeedPageResult? lastResult, Exception? error, FeedEngineState state);

public sealed record FeedEngineState(
    IReadOnlyList<VideoSummary> Videos,
    bool IsLoading,
    bool IsLoadingMore,
    bool HasMore,
    string? ContinuationToken,
    string? StatusMessage,
    bool IsSuccess,
    Exception? LastError,
    string? PaginationError = null,
    FeedAuthenticationStatus AuthenticationStatus = FeedAuthenticationStatus.None);

public sealed record FeedEngineSnapshot(
    IReadOnlyList<VideoSummary> Videos,
    string? ContinuationToken,
    bool HasMore,
    string? StatusMessage,
    bool IsSuccess,
    Exception? LastError,
    string? PaginationError,
    VideoListStatus? ExplicitStatus = null,
    FeedAuthenticationStatus AuthenticationStatus = FeedAuthenticationStatus.None);

public class PagedFeedEngine : IVideoListSource
{
    private static readonly ILogger Logger = Log.ForContext<PagedFeedEngine>();

    private readonly string _defaultEmptyDescription,
        _defaultEmptyIcon,
        _defaultEmptyTitle,
        _defaultIcon,
        _defaultTitle;

    private readonly Lock _lock = new();
    private readonly string _paginationLoadingMessage;
    private readonly HashSet<string> _videoIds = new(StringComparer.Ordinal);
    private readonly List<VideoSummary> _videos = [];
    private FeedAuthenticationStatus _authenticationStatus;
    private string? _continuationToken;
    private CancellationTokenSource? _cts;
    private long _currentGeneration;
    private bool _disposed;
    private VideoListStatus? _explicitStatus;
    private FeedPageFetcher? _fetcher;
    private bool _hasMore, _isLoading, _isLoadingMore, _isSuccess = true;
    private Exception? _lastError;
    private FeedPageResult? _lastResult;
    private string? _loadingMessage, _paginationError, _statusMessage;
    private FeedStatusMapper? _statusMapper;

    public PagedFeedEngine(
        FeedPageFetcher? fetcher = null,
        FeedStatusMapper? statusMapper = null,
        string? loadingMessage = null,
        string paginationLoadingMessage = "Loading more videos…",
        VideoListStatus? initialStatus = null,
        string defaultTitle = "Videos",
        string defaultEmptyTitle = "No videos found",
        string defaultEmptyDescription = "No videos are available right now.",
        string defaultEmptyIcon = "applications-internet-symbolic",
        string defaultIcon = "video-x-generic-symbolic")
    {
        _fetcher = fetcher;
        _statusMapper = statusMapper;
        _loadingMessage = loadingMessage;
        _paginationLoadingMessage = paginationLoadingMessage;
        _explicitStatus = initialStatus;
        _defaultTitle = defaultTitle;
        _defaultEmptyTitle = defaultEmptyTitle;
        _defaultEmptyDescription = defaultEmptyDescription;
        _defaultEmptyIcon = defaultEmptyIcon;
        _defaultIcon = defaultIcon;
        UpdateStateUnsafe();
    }

    public FeedEngineState EngineState { get; private set; } = null!;

    public IReadOnlyList<VideoSummary> Videos => EngineState.Videos;
    public bool IsLoading => EngineState.IsLoading;
    public bool IsLoadingMore => EngineState.IsLoadingMore;
    public string? ContinuationToken => EngineState.ContinuationToken;
    public bool IsSuccess => EngineState.IsSuccess;
    public string? StatusMessage => EngineState.StatusMessage;
    public string? PaginationError => EngineState.PaginationError;
    public VideoListPresentationState State { get; private set; } = null!;
    public bool HasMore => EngineState.HasMore;

    public event EventHandler<VideoListPresentationState>? StateChanged;

    public async Task RefreshAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        if (!_disposed) await ExecuteFetchAsync(true, count).ConfigureAwait(false);
    }

    public async Task LoadMoreAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (_isLoading || _isLoadingMore || !_hasMore || _fetcher is null)
                return;
        }

        await ExecuteFetchAsync(false, count).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelPendingRequestsUnsafe();
        }

        GC.SuppressFinalize(this);
    }

    public event EventHandler<FeedEngineState>? EngineStateChanged;

    public static PagedFeedEngine Create<TPage>(
        Func<int, CancellationToken, Task<TPage>> fetchFirstPage,
        Func<string?, int, CancellationToken, Task<TPage>> fetchNextPage,
        Func<TPage, FeedPageResult> extractResult,
        FeedStatusMapper? statusMapper = null,
        string? loadingMessage = null,
        string paginationLoadingMessage = "Loading more videos…",
        VideoListStatus? initialStatus = null,
        string defaultTitle = "Videos",
        string defaultEmptyTitle = "No videos found",
        string defaultEmptyDescription = "No videos are available right now.",
        string defaultEmptyIcon = "applications-internet-symbolic",
        string defaultIcon = "video-x-generic-symbolic")
    {
        return new PagedFeedEngine(async (token, count, ct) =>
                extractResult(token is null
                    ? await fetchFirstPage(count, ct).ConfigureAwait(false)
                    : await fetchNextPage(token, count, ct).ConfigureAwait(false)),
            statusMapper, loadingMessage, paginationLoadingMessage, initialStatus,
            defaultTitle, defaultEmptyTitle, defaultEmptyDescription, defaultEmptyIcon, defaultIcon);
    }

    public void Configure(
        FeedPageFetcher fetcher, FeedStatusMapper? statusMapper = null,
        string? loadingMessage = null, VideoListStatus? initialStatus = null)
    {
        lock (_lock)
        {
            _fetcher = fetcher;
            if (statusMapper != null) _statusMapper = statusMapper;
            if (loadingMessage != null) _loadingMessage = loadingMessage;
            if (initialStatus != null) _explicitStatus = initialStatus;
            UpdateStateUnsafe();
        }
    }

    public void SetLoadingMessage(string? loadingMessage)
    {
        lock (_lock)
        {
            _loadingMessage = loadingMessage;
            UpdateStateUnsafe();
        }
    }

    public void SetStatus(VideoListStatus status)
    {
        lock (_lock)
        {
            _explicitStatus = status;
            UpdateStateUnsafe();
        }

        PublishState();
    }

    public void SetVideos(
        IReadOnlyList<VideoSummary> videos, string? continuationToken = null, bool? hasMore = null,
        VideoListStatus? status = null, string? statusMessage = null, bool isSuccess = true)
    {
        ApplyState(videos, continuationToken, hasMore ?? !string.IsNullOrEmpty(continuationToken),
            statusMessage, isSuccess, null, null, status ?? _explicitStatus, FeedAuthenticationStatus.None);
    }

    public void Reset(VideoListStatus? status = null, string? statusMessage = null)
    {
        ApplyState([], null, false, statusMessage, _isSuccess, null, null, status, FeedAuthenticationStatus.None);
    }

    public FeedEngineSnapshot CaptureSnapshot()
    {
        lock (_lock)
        {
            return new FeedEngineSnapshot([.. _videos], _continuationToken, _hasMore, _statusMessage,
                _isSuccess, _lastError, _paginationError, _explicitStatus, _authenticationStatus);
        }
    }

    public void RestoreSnapshot(FeedEngineSnapshot s)
    {
        ArgumentNullException.ThrowIfNull(s);
        ApplyState(s.Videos, s.ContinuationToken, s.HasMore, s.StatusMessage, s.IsSuccess,
            s.LastError, s.PaginationError, s.ExplicitStatus, s.AuthenticationStatus);
    }

    private void ApplyState(
        IReadOnlyList<VideoSummary> videos, string? continuationToken, bool hasMore,
        string? statusMessage, bool isSuccess, Exception? lastError, string? paginationError,
        VideoListStatus? explicitStatus, FeedAuthenticationStatus authStatus)
    {
        lock (_lock)
        {
            CancelPendingRequestsUnsafe();
            _videos.Clear();
            _videoIds.Clear();
            AppendUniqueVideosLocked(videos);
            _continuationToken = continuationToken;
            _hasMore = hasMore;
            _isLoading = false;
            _isLoadingMore = false;
            _statusMessage = statusMessage;
            _lastResult = null;
            _lastError = lastError;
            _paginationError = paginationError;
            _isSuccess = isSuccess;
            _explicitStatus = explicitStatus;
            _authenticationStatus = authStatus;
            UpdateStateUnsafe();
        }

        PublishState();
    }

    private void AppendUniqueVideosLocked(IReadOnlyList<VideoSummary> videos)
    {
        foreach (var video in videos)
            if (!video.IsShort && _videoIds.Add(video.Id))
                _videos.Add(video);
    }

    private void CancelPendingRequestsUnsafe()
    {
        ++_currentGeneration;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task ExecuteFetchAsync(bool isRefresh, int count)
    {
        CancellationToken token;
        long generation;
        string? tokenForFetch, priorToken;
        FeedPageFetcher? fetcher;
        bool priorHasMore;

        lock (_lock)
        {
            if (_disposed || (!isRefresh && (_isLoading || _isLoadingMore || !_hasMore || _fetcher is null)))
                return;

            CancelPendingRequestsUnsafe();
            generation = _currentGeneration;
            _cts = new CancellationTokenSource();
            token = _cts.Token;

            _isLoading = isRefresh;
            _isLoadingMore = !isRefresh;
            _paginationError = null;
            _authenticationStatus = FeedAuthenticationStatus.None;
            priorToken = _continuationToken;
            priorHasMore = _hasMore;
            if (isRefresh) _continuationToken = null;
            tokenForFetch = isRefresh ? null : _continuationToken;
            fetcher = _fetcher;
            _explicitStatus = null;
            UpdateStateUnsafe();
        }

        PublishState();

        if (fetcher is null)
        {
            lock (_lock)
            {
                if (generation != _currentGeneration || _disposed) return;
                _isLoading = _isLoadingMore = false;
                UpdateStateUnsafe();
            }

            PublishState();
            return;
        }

        try
        {
            var result = await fetcher(tokenForFetch, count, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            lock (_lock)
            {
                if (generation != _currentGeneration || _disposed) return;

                _lastResult = result;
                _lastError = null;
                _isSuccess = result.IsSuccess;
                _statusMessage = result.StatusMessage;
                _authenticationStatus = result.AuthenticationStatus;

                if (result.IsSuccess)
                {
                    if (isRefresh)
                    {
                        _videos.Clear();
                        _videoIds.Clear();
                    }

                    AppendUniqueVideosLocked(result.Videos);
                    _continuationToken = result.ContinuationToken;
                    _hasMore = !string.IsNullOrEmpty(_continuationToken);
                    _paginationError = null;
                }
                else if (isRefresh)
                {
                    if (result.ClearExistingOnFailure)
                    {
                        _videos.Clear();
                        _videoIds.Clear();
                        _continuationToken = null;
                        _hasMore = false;
                        _paginationError = null;
                    }
                    else if (_videos.Count > 0)
                    {
                        _continuationToken = priorToken;
                        _hasMore = priorHasMore;
                        _paginationError = ResolvePaginationError(result.StatusMessage);
                    }
                    else
                    {
                        _hasMore = false;
                        _paginationError = null;
                    }
                }
                else
                {
                    _paginationError = ResolvePaginationError(result.StatusMessage);
                }

                _isLoading = _isLoadingMore = false;
                UpdateStateUnsafe();
            }

            PublishState();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                if (generation != _currentGeneration || _disposed) return;
                Logger.Warning(ex, "Feed page fetch failed");
                _lastError = ex;
                _isSuccess = false;
                if (!isRefresh || _videos.Count > 0)
                {
                    if (isRefresh)
                    {
                        _continuationToken = priorToken;
                        _hasMore = priorHasMore;
                    }

                    _paginationError = ResolvePaginationError(null);
                }
                else
                {
                    _hasMore = false;
                    _paginationError = null;
                }

                _isLoading = _isLoadingMore = false;
                UpdateStateUnsafe();
            }

            PublishState();
        }
    }

    private void UpdateStateUnsafe()
    {
        var videosSnapshot = _videos.ToArray();
        var engineState = new FeedEngineState(
            videosSnapshot, _isLoading, _isLoadingMore, _hasMore,
            _continuationToken, _statusMessage, _isSuccess, _lastError, _paginationError, _authenticationStatus);

        var status = _explicitStatus
                     ?? _statusMapper?.Invoke(_lastResult, _lastError, engineState)
                     ?? ComputeDefaultStatus(_lastError, videosSnapshot, _isSuccess, _statusMessage);

        EngineState = engineState;
        State = new VideoListPresentationState(
            videosSnapshot, _isLoading, _isLoadingMore, status,
            _isLoading ? _loadingMessage : null, _paginationLoadingMessage, _paginationError);
    }

    private static string ResolvePaginationError(string? detail)
    {
        return !string.IsNullOrWhiteSpace(detail)
            ? detail
            : "Could not load more videos. Check your connection and try again.";
    }

    private VideoListStatus ComputeDefaultStatus(Exception? error, VideoSummary[] videos, bool isSuccess,
        string? statusMessage)
    {
        if (error is not null || !isSuccess)
            return new VideoListStatus(_defaultTitle,
                !string.IsNullOrWhiteSpace(statusMessage)
                    ? statusMessage
                    : "Failed to load videos. Check your network connection and try again.",
                "network-error-symbolic", true);

        return videos.Length != 0
            ? new VideoListStatus(_defaultTitle, string.Empty, _defaultIcon)
            : new VideoListStatus(_defaultEmptyTitle,
                !string.IsNullOrWhiteSpace(statusMessage) ? statusMessage : _defaultEmptyDescription,
                _defaultEmptyIcon);
    }

    private void PublishState()
    {
        VideoListPresentationState presentation;
        FeedEngineState engine;
        lock (_lock)
        {
            presentation = State;
            engine = EngineState;
        }

        StateChanged?.Invoke(this, presentation);
        EngineStateChanged?.Invoke(this, engine);
    }
}