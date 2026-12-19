using System.ComponentModel;
using System.Runtime.CompilerServices;
using Serilog;
using SilverScreen.Account.Auth;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Browsing.Subscriptions;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Subscriptions;

public sealed record SubscriptionsViewState(
    IReadOnlyList<SubscribedChannel> Channels,
    SubscribedChannel? SelectedChannel,
    IReadOnlyList<VideoSummary> Videos,
    bool IsLoading,
    bool IsLoadingMore,
    bool HasMore,
    AuthenticatedSubscriptionsStatus Status,
    string Summary,
    bool IsSuccess,
    string? PaginationError = null)
{
    public static SubscriptionsViewState Empty { get; } = new(
        [],
        null,
        [],
        false,
        false,
        false,
        AuthenticatedSubscriptionsStatus.Success,
        string.Empty,
        true);
}

public sealed class SubscriptionsViewModel : INotifyPropertyChanged, IVideoListSource
{
    private static readonly ILogger Logger = Log.ForContext<SubscriptionsViewModel>();
    private readonly INativeAuthService? _authService;
    private readonly IChannelService _channelService;
    private readonly List<VideoSummary> _channelVideos = [];
    private readonly List<SubscribedChannel> _channels = [];
    private readonly PagedFeedEngine _engine;
    private readonly List<VideoSummary> _feedVideos = [];
    private readonly Lock _lock = new();
    private readonly Action? _openWebLogin;
    private readonly ISessionService _sessionService;

    private readonly IAuthenticatedSubscriptionsService _subscriptionsService;
    private CancellationTokenSource? _channelCts;
    private uint _channelGeneration;
    private bool _disposed;
    private string? _feedContinuationToken;
    private AuthenticatedSubscriptionsStatus _feedStatus = AuthenticatedSubscriptionsStatus.Success;
    private bool _feedSuccess = true;
    private string _feedSummary = string.Empty;
    private bool _hasMoreFeed;
    private int _lastRequestedCount = VideoFeedConstants.DefaultPageSize;
    private bool _loadedAtLeastOnce;
    private CancellationTokenSource? _refreshCts;
    private uint _refreshGeneration;
    private SubscribedChannel? _selectedChannel;

    public SubscriptionsViewModel(
        IAuthenticatedSubscriptionsService subscriptionsService,
        IChannelService channelService,
        ISessionService sessionService,
        Action? openWebLogin = null,
        INativeAuthService? authService = null)
    {
        _subscriptionsService = subscriptionsService ?? throw new ArgumentNullException(nameof(subscriptionsService));
        _channelService = channelService ?? throw new ArgumentNullException(nameof(channelService));
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _openWebLogin = openWebLogin;
        _authService = authService;

        _engine = new PagedFeedEngine(
            FetchCurrentFeedPageAsync,
            (_, _, _) => MapState(State, _openWebLogin, _authService).Status,
            defaultTitle: "Subscriptions",
            clearOnRefresh: false);

        _engine.EngineStateChanged += OnEngineStateChanged;

        if (!IsSessionActive())
            State = new SubscriptionsViewState(
                [],
                null,
                [],
                false,
                false,
                false,
                AuthenticatedSubscriptionsStatus.AuthenticationRequired,
                SessionGate.SubscriptionsSignedOutMessage,
                false);
    }

    public SubscriptionsViewModel(
        IAuthenticatedSubscriptionsService subscriptionsService,
        IChannelService channelService,
        ISessionService sessionService,
        bool subscribeSessionEvents,
        Action? openWebLogin = null,
        INativeAuthService? authService = null) : this(subscriptionsService, channelService, sessionService,
        openWebLogin, authService)
    {
        if (subscribeSessionEvents)
            sessionService.SessionChanged += OnSessionChanged;
    }

    public SubscriptionsViewState State
    {
        get;
        private set
        {
            field = value;
            OnPropertyChanged();
            StateChanged?.Invoke(this, value);
            VideoListStateChanged?.Invoke(this, ((IVideoListSource)this).State);
        }
    } = SubscriptionsViewState.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelRefreshLoadUnsafe();
            CancelChannelLoadUnsafe();
        }

        _sessionService.SessionChanged -= OnSessionChanged;
        _engine.Dispose();
    }

    public bool HasMore => State.HasMore;

    VideoListPresentationState IVideoListSource.State => MapState(State, _openWebLogin, _authService);

    event EventHandler<VideoListPresentationState>? IVideoListSource.StateChanged
    {
        add => VideoListStateChanged += value;
        remove => VideoListStateChanged -= value;
    }

    public async Task RefreshAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ThrowIfDisposed();
        _lastRequestedCount = Math.Max(count, 1);

        lock (_lock)
        {
            // A new refresh supersedes any in-flight refresh or channel upload fetch.
            CancelRefreshLoadUnsafe();
            CancelChannelLoadUnsafe();
        }

        if (!IsSessionActive())
        {
            lock (_lock)
            {
                _feedVideos.Clear();
                _channels.Clear();
                _channelVideos.Clear();
                _selectedChannel = null;
                _loadedAtLeastOnce = false;
                _feedContinuationToken = null;
                _hasMoreFeed = false;
            }

            _engine.Reset();
            State = new SubscriptionsViewState(
                [],
                null,
                [],
                false,
                false,
                false,
                AuthenticatedSubscriptionsStatus.AuthenticationRequired,
                SessionGate.SubscriptionsSignedOutMessage,
                false);
            return;
        }

        uint generation;
        CancellationToken cancellationToken;
        lock (_lock)
        {
            var refreshCts = new CancellationTokenSource();
            _refreshCts = refreshCts;
            generation = ++_refreshGeneration;
            cancellationToken = refreshCts.Token;
        }

        State = State with
        {
            IsLoading = true,
            Summary = ""
        };

        try
        {
            if (_selectedChannel is { } activeChannel)
            {
                var activeChannelsResult = await _subscriptionsService.LoadSubscribedChannelsAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (!IsRefreshCurrent(generation, cancellationToken))
                    return;

                lock (_lock)
                {
                    _channels.Clear();
                    _channels.AddRange(activeChannelsResult.Channels);
                    _loadedAtLeastOnce = true;
                }

                await RefreshSelectedChannelAsync(activeChannel, generation, cancellationToken).ConfigureAwait(false);
                return;
            }

            var channelsTask = _subscriptionsService.LoadSubscribedChannelsAsync(cancellationToken);
            var feedTask = _subscriptionsService.LoadFirstFeedPageAsync(_lastRequestedCount, cancellationToken);

            await Task.WhenAll(channelsTask, feedTask).ConfigureAwait(false);

            if (!IsRefreshCurrent(generation, cancellationToken))
                return;

            var channelsResult = await channelsTask.ConfigureAwait(false);
            var feedResult = await feedTask.ConfigureAwait(false);

            if (!IsRefreshCurrent(generation, cancellationToken))
                return;

            lock (_lock)
            {
                _channels.Clear();
                _channels.AddRange(channelsResult.Channels);

                _feedVideos.Clear();
                _feedVideos.AddRange(feedResult.FeedPage.Videos.Where(v => !v.IsShort).DistinctBy(v => v.Id));
                _feedContinuationToken = feedResult.FeedPage.ContinuationToken;
                _hasMoreFeed = !string.IsNullOrEmpty(_feedContinuationToken);
                _feedStatus = feedResult.Status;
                _feedSummary = feedResult.StatusMessage;
                _feedSuccess = feedResult.Status is AuthenticatedSubscriptionsStatus.Success
                    or AuthenticatedSubscriptionsStatus.Empty;
                _loadedAtLeastOnce = true;
            }

            if (!IsRefreshCurrent(generation, cancellationToken))
                return;

            List<VideoSummary> feedSnapshot;
            string? continuationToken;
            bool hasMoreFeed;
            string feedSummary;
            bool feedSuccess;
            lock (_lock)
            {
                feedSnapshot = [.. _feedVideos];
                continuationToken = _feedContinuationToken;
                hasMoreFeed = _hasMoreFeed;
                feedSummary = _feedSummary;
                feedSuccess = _feedSuccess;
            }

            _engine.SetVideos(
                feedSnapshot,
                continuationToken,
                hasMoreFeed,
                statusMessage: feedSummary,
                isSuccess: feedSuccess);

            UpdateViewState();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer refresh, session change, or dispose — ignored.
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to refresh subscriptions");
            if (!IsRefreshCurrent(generation, cancellationToken))
                return;

            State = State with
            {
                IsLoading = false,
                HasMore = false,
                Status = AuthenticatedSubscriptionsStatus.TemporaryBackendFailure,
                Summary = SessionGate.SubscriptionsErrorMessage,
                IsSuccess = false
            };
        }
    }

    public Task LoadMoreAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ThrowIfDisposed();
        if (State.IsLoading || State.IsLoadingMore || !State.HasMore)
            return Task.CompletedTask;

        _lastRequestedCount = Math.Max(count, 1);
        return _engine.LoadMoreAsync(count);
    }

    private event EventHandler<VideoListPresentationState>? VideoListStateChanged;

    public event EventHandler<SubscriptionsViewState>? StateChanged;

    public Task LoadAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ThrowIfDisposed();

        if (State.IsLoading || State.IsLoadingMore || (_loadedAtLeastOnce &&
                                                       !SessionGate.IsAuthInvalid(State.Status) &&
                                                       (State.Videos.Count > 0 || State.Channels.Count > 0 ||
                                                        State.IsSuccess)))
            return Task.CompletedTask;

        return RefreshAsync(count);
    }

    public async Task SelectChannelAsync(SubscribedChannel? channel, int batchSize = VideoFeedConstants.DefaultPageSize)
    {
        ThrowIfDisposed();

        if (channel is null)
        {
            if (_selectedChannel is null)
                return;

            List<VideoSummary> feedSnapshot;
            string? continuationToken;
            bool hasMoreFeed;
            string feedSummary;
            bool feedSuccess;
            lock (_lock)
            {
                _selectedChannel = null;
                _channelVideos.Clear();
                feedSnapshot = [.. _feedVideos];
                continuationToken = _feedContinuationToken;
                hasMoreFeed = _hasMoreFeed;
                feedSummary = _feedSummary;
                feedSuccess = _feedSuccess;
            }

            _engine.SetVideos(
                feedSnapshot,
                continuationToken,
                hasMoreFeed,
                statusMessage: feedSummary,
                isSuccess: feedSuccess);

            UpdateViewState();
            return;
        }

        if (_selectedChannel is { } current &&
            (ReferenceEquals(current, channel) ||
             (!string.IsNullOrWhiteSpace(channel.Id) && current.Id == channel.Id) ||
             (!string.IsNullOrWhiteSpace(channel.Url) && current.Url == channel.Url)))
            return;

        _selectedChannel = channel;
        var pageSize = Math.Max(batchSize, 1);

        List<VideoSummary> inMemoryMatches;
        lock (_lock)
        {
            inMemoryMatches = [.. _feedVideos.Where(v => IsMatchingChannel(v, channel))];
            _channelVideos.Clear();
            _channelVideos.AddRange(inMemoryMatches);
        }

        // Configure engine for channel uploads
        _engine.SetVideos(
            inMemoryMatches,
            null,
            true,
            statusMessage: inMemoryMatches.Count == 0 ? $"Loading {channel.Title} uploads…" : string.Empty,
            isSuccess: true);

        State = State with
        {
            SelectedChannel = channel,
            Videos = [.. inMemoryMatches],
            IsLoading = inMemoryMatches.Count == 0,
            IsLoadingMore = inMemoryMatches.Count > 0,
            HasMore = true,
            Status = AuthenticatedSubscriptionsStatus.Success,
            Summary = inMemoryMatches.Count == 0 ? $"Loading {channel.Title} uploads…" : string.Empty,
            IsSuccess = true
        };

        uint channelGeneration;
        CancellationToken channelToken;
        lock (_lock)
        {
            // A new channel selection supersedes any in-flight channel upload fetch.
            CancelChannelLoadUnsafe();
            var channelCts = new CancellationTokenSource();
            _channelCts = channelCts;
            channelGeneration = ++_channelGeneration;
            channelToken = channelCts.Token;
        }

        try
        {
            var page = await _channelService.GetChannelAsync(
                channel.Url,
                channel.Title,
                ChannelVideoSort.Newest,
                null,
                pageSize,
                channelToken).ConfigureAwait(false);

            if (_disposed || channelToken.IsCancellationRequested ||
                !IsChannelGenerationCurrent(channelGeneration) || _selectedChannel != channel)
                return;

            if (page.IsSuccess)
            {
                List<VideoSummary> channelSnapshot;
                lock (_lock)
                {
                    foreach (var video in page.Videos)
                        if (_channelVideos.All(existing => existing.Id != video.Id))
                            _channelVideos.Add(video);
                    channelSnapshot = [.. _channelVideos];
                }

                _engine.SetVideos(
                    channelSnapshot,
                    page.NextContinuationToken,
                    !string.IsNullOrEmpty(page.NextContinuationToken),
                    statusMessage: string.Empty,
                    isSuccess: true);
            }
            else
            {
                List<VideoSummary> channelSnapshot;
                lock (_lock)
                {
                    channelSnapshot = [.. _channelVideos];
                }

                _engine.SetVideos(
                    channelSnapshot,
                    null,
                    false,
                    statusMessage: page.StatusMessage ?? "Could not load channel uploads.",
                    isSuccess: channelSnapshot.Count > 0);
            }

            UpdateViewState();
        }
        catch (OperationCanceledException) when (channelToken.IsCancellationRequested)
        {
            // Superseded by a newer channel selection, refresh, session change, or dispose — ignored.
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to load background channel uploads");
            if (_disposed || channelToken.IsCancellationRequested ||
                !IsChannelGenerationCurrent(channelGeneration) || _selectedChannel != channel)
                return;

            List<VideoSummary> channelSnapshot;
            lock (_lock)
            {
                channelSnapshot = [.. _channelVideos];
            }

            _engine.SetVideos(
                channelSnapshot,
                null,
                false,
                statusMessage: "Failed to load channel uploads.",
                isSuccess: channelSnapshot.Count > 0);

            UpdateViewState();
        }
    }

    private static bool IsMatchingChannel(VideoSummary video, SubscribedChannel channel)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(channel);

        if (video.Channels.Count > 0)
        {
            foreach (var collaborator in video.Channels.AsSpan())
            {
                if (IsMatchingChannelIdentity(collaborator.Url, collaborator.Name, channel))
                    return true;
            }
        }

        return IsMatchingChannelIdentity(video.ChannelUrl, video.ChannelName, channel);
    }

    private static bool IsMatchingChannelIdentity(string? videoChannelUrl, string? videoChannelName, SubscribedChannel channel)
    {
        if (!string.IsNullOrWhiteSpace(videoChannelUrl) && !string.IsNullOrWhiteSpace(channel.Url))
        {
            var vUrl = videoChannelUrl.TrimEnd('/');
            var cUrl = channel.Url.TrimEnd('/');
            if (vUrl.EndsWith("/videos", StringComparison.OrdinalIgnoreCase))
                vUrl = vUrl[..^7];
            if (cUrl.EndsWith("/videos", StringComparison.OrdinalIgnoreCase))
                cUrl = cUrl[..^7];

            if (string.Equals(vUrl, cUrl, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(channel.Id))
            if (!string.IsNullOrWhiteSpace(videoChannelUrl) &&
                videoChannelUrl.Contains(channel.Id, StringComparison.OrdinalIgnoreCase))
                return true;

        if (string.IsNullOrWhiteSpace(videoChannelName) || string.IsNullOrWhiteSpace(channel.Title)) return false;
        return string.Equals(videoChannelName, channel.Title, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<FeedPageResult> FetchCurrentFeedPageAsync(string? token, int count, CancellationToken ct)
    {
        SubscribedChannel? selected;
        uint feedGeneration;
        lock (_lock)
        {
            selected = _selectedChannel;
            feedGeneration = _refreshGeneration;
        }

        if (selected is not null)
        {
            var page = await _channelService.GetChannelAsync(
                selected.Url,
                selected.Title,
                ChannelVideoSort.Newest,
                token,
                count,
                ct).ConfigureAwait(false);

            return new FeedPageResult(
                page.Videos,
                page.IsSuccess ? page.NextContinuationToken : null,
                page.IsSuccess,
                page.StatusMessage);
        }

        var res = token is null
            ? await _subscriptionsService.LoadFirstFeedPageAsync(count, ct).ConfigureAwait(false)
            : await _subscriptionsService.LoadNextFeedPageAsync(count, ct).ConfigureAwait(false);

        bool feedSuccess;
        lock (_lock)
        {
            if (feedGeneration != _refreshGeneration || _disposed || ct.IsCancellationRequested ||
                !IsSessionActive())
                return new FeedPageResult(
                    res.FeedPage.Videos,
                    res.Status is AuthenticatedSubscriptionsStatus.Success or AuthenticatedSubscriptionsStatus.Empty
                        ? res.FeedPage.ContinuationToken
                        : null,
                    res.Status is AuthenticatedSubscriptionsStatus.Success
                        or AuthenticatedSubscriptionsStatus.Empty,
                    res.StatusMessage);

            if (res.Status is AuthenticatedSubscriptionsStatus.Success or AuthenticatedSubscriptionsStatus.Empty)
            {
                if (res.Status == AuthenticatedSubscriptionsStatus.Success)
                    foreach (var video in res.FeedPage.Videos
                                 .Where(v => !v.IsShort)
                                 .Where(video => _feedVideos.All(existing => existing.Id != video.Id)))
                        _feedVideos.Add(video);

                _feedContinuationToken = res.FeedPage.ContinuationToken;
                _hasMoreFeed = !string.IsNullOrEmpty(_feedContinuationToken);
            }
            else if (SessionGate.IsAuthInvalid(res.Status))
            {
                _feedContinuationToken = null;
                _hasMoreFeed = false;
            }

            _feedStatus = res.Status;
            _feedSummary = res.StatusMessage;
            _feedSuccess =
                res.Status is AuthenticatedSubscriptionsStatus.Success or AuthenticatedSubscriptionsStatus.Empty;
            feedSuccess = _feedSuccess;
        }

        return new FeedPageResult(
            res.FeedPage.Videos,
            res.Status is AuthenticatedSubscriptionsStatus.Success or AuthenticatedSubscriptionsStatus.Empty
                ? res.FeedPage.ContinuationToken
                : null,
            feedSuccess,
            res.StatusMessage);
    }

    private async Task RefreshSelectedChannelAsync(
        SubscribedChannel activeChannel,
        uint generation,
        CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            List<VideoSummary> inMemoryMatches = [.. _feedVideos.Where(v => IsMatchingChannel(v, activeChannel))];
            _channelVideos.Clear();
            _channelVideos.AddRange(inMemoryMatches);
        }

        var page = await _channelService.GetChannelAsync(
            activeChannel.Url,
            activeChannel.Title,
            ChannelVideoSort.Newest,
            null,
            _lastRequestedCount,
            cancellationToken).ConfigureAwait(false);

        if (!IsRefreshCurrent(generation, cancellationToken) || _selectedChannel != activeChannel)
            return;

        if (page.IsSuccess)
        {
            List<VideoSummary> channelSnapshot;
            lock (_lock)
            {
                foreach (var video in page.Videos)
                    if (_channelVideos.All(existing => existing.Id != video.Id))
                        _channelVideos.Add(video);
                channelSnapshot = [.. _channelVideos];
            }

            _engine.SetVideos(
                channelSnapshot,
                page.NextContinuationToken,
                !string.IsNullOrEmpty(page.NextContinuationToken),
                statusMessage: string.Empty,
                isSuccess: true);
        }
        else
        {
            List<VideoSummary> channelSnapshot;
            lock (_lock)
            {
                channelSnapshot = [.. _channelVideos];
            }

            _engine.SetVideos(
                channelSnapshot,
                null,
                false,
                statusMessage: page.StatusMessage ?? "Could not load channel uploads.",
                isSuccess: channelSnapshot.Count > 0);
        }

        UpdateViewState();
    }

    private void OnEngineStateChanged(object? sender, FeedEngineState engineState)
    {
        UpdateViewState();
    }

    private void UpdateViewState()
    {
        var engineState = _engine.EngineState;
        List<SubscribedChannel> channelsSnapshot;
        SubscribedChannel? selectedChannel;
        AuthenticatedSubscriptionsStatus feedStatus;
        lock (_lock)
        {
            channelsSnapshot = [.. _channels];
            selectedChannel = _selectedChannel;
            feedStatus = _feedStatus;
        }

        var status = selectedChannel != null
            ? engineState.IsSuccess
                ? AuthenticatedSubscriptionsStatus.Success
                : AuthenticatedSubscriptionsStatus.TemporaryBackendFailure
            : feedStatus;
        State = new SubscriptionsViewState(
            channelsSnapshot,
            selectedChannel,
            engineState.Videos,
            engineState.IsLoading,
            engineState.IsLoadingMore,
            engineState.HasMore,
            status,
            engineState.StatusMessage ?? string.Empty,
            engineState.IsSuccess,
            engineState.PaginationError);
    }

    private bool IsSessionActive()
    {
        return SessionGate.RequireSignedIn(_sessionService);
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (IsSessionActive())
        {
            if (_loadedAtLeastOnce) RefreshAsync(_lastRequestedCount).FireAndForget(Logger);
        }
        else
        {
            lock (_lock)
            {
                // Signing out supersedes any in-flight refresh or channel upload fetch.
                CancelRefreshLoadUnsafe();
                CancelChannelLoadUnsafe();
                _feedVideos.Clear();
                _channels.Clear();
                _channelVideos.Clear();
                _selectedChannel = null;
                _loadedAtLeastOnce = false;
            }

            _engine.Reset();
            State = new SubscriptionsViewState(
                [],
                null,
                [],
                false,
                false,
                false,
                AuthenticatedSubscriptionsStatus.AuthenticationRequired,
                SessionGate.SubscriptionsSignedOutMessage,
                false);
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    // Must be called while holding _lock.
    private void CancelRefreshLoadUnsafe()
    {
        ++_refreshGeneration;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
    }

    // Must be called while holding _lock.
    private void CancelChannelLoadUnsafe()
    {
        ++_channelGeneration;
        _channelCts?.Cancel();
        _channelCts?.Dispose();
        _channelCts = null;
    }

    private bool IsRefreshCurrent(uint generation, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return !_disposed && !cancellationToken.IsCancellationRequested && generation == _refreshGeneration;
        }
    }

    private bool IsChannelGenerationCurrent(uint generation)
    {
        lock (_lock)
        {
            return !_disposed && generation == _channelGeneration;
        }
    }

    private static VideoListPresentationState MapState(SubscriptionsViewState state, Action? openWebLogin = null,
        INativeAuthService? authService = null, string? paginationError = null)
    {
        var safePaginationError = string.IsNullOrWhiteSpace(paginationError ?? state.PaginationError)
            ? null
            : "YouTube couldn’t load more subscription videos. Try again in a moment.";
        VideoListStatus status;
        switch (state.Status)
        {
            case AuthenticatedSubscriptionsStatus.AuthenticationRequired:
            case AuthenticatedSubscriptionsStatus.AuthenticationRejected:
                var action = authService != null
                    ? () => authService.StartAuthAsync().FireAndForget(Logger)
                    : openWebLogin;
                status = new VideoListStatus(
                    SessionGate.SubscriptionsSignedOutTitle,
                    state.Status == AuthenticatedSubscriptionsStatus.AuthenticationRejected
                        ? SessionGate.SessionNoLongerValidMessage
                        : SessionGate.SubscriptionsSignedOutMessage,
                    "avatar-default-symbolic",
                    false,
                    state.Status == AuthenticatedSubscriptionsStatus.AuthenticationRejected
                        ? SessionGate.SignInAgainActionLabel
                        : SessionGate.SignInActionLabel,
                    action);
                break;

            case AuthenticatedSubscriptionsStatus.TemporaryBackendFailure:
                status = new VideoListStatus(
                    SessionGate.SubscriptionsErrorTitle,
                    SessionGate.SubscriptionsErrorMessage,
                    "network-error-symbolic",
                    true);
                break;

            case AuthenticatedSubscriptionsStatus.Empty:
            case AuthenticatedSubscriptionsStatus.Success:
            default:
                if (!state.IsSuccess)
                {
                    status = new VideoListStatus(
                        SessionGate.SubscriptionsErrorTitle,
                        SessionGate.SubscriptionsErrorMessage,
                        "network-error-symbolic",
                        true);
                }
                else if (state.Videos.Count == 0)
                {
                    if (state.SelectedChannel is not null)
                        status = new VideoListStatus(
                            "No videos found",
                            $"No videos found for {state.SelectedChannel.Title}.",
                            "video-x-generic-symbolic");
                    else
                        status = new VideoListStatus(
                            SessionGate.SubscriptionsEmptyTitle,
                            SessionGate.SubscriptionsEmptyMessage,
                            "subscriptions-symbolic");
                }
                else
                {
                    status = new VideoListStatus(
                        "Subscriptions",
                        string.Empty,
                        "subscriptions-symbolic");
                }

                break;
        }

        return new VideoListPresentationState(
            state.Videos,
            state.IsLoading,
            state.IsLoadingMore,
            status,
            PaginationError: safePaginationError);
    }
}