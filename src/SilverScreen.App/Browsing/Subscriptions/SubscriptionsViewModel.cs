using CommunityToolkit.Mvvm.ComponentModel;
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
    AuthenticatedFeedStatus Status,
    string Summary,
    bool IsSuccess,
    string? PaginationError = null)
{
    public static SubscriptionsViewState Empty { get; } = new(
        [], null, [], false, false, false, AuthenticatedFeedStatus.Success, string.Empty, true);
}

public sealed class SubscriptionsViewModel : ObservableObject, IVideoListSource
{
    private static readonly ILogger Logger = Log.ForContext<SubscriptionsViewModel>();
    private readonly INativeAuthService? _authService;
    private readonly IChannelService _channelService;
    private readonly List<SubscribedChannel> _channels = [];
    private readonly PagedFeedEngine _engine;
    private readonly Lock _lock = new();
    private readonly Action? _openWebLogin;
    private readonly ISessionService _sessionService;
    private readonly IAuthenticatedSubscriptionsService _subscriptionsService;
    private bool _disposed;
    private AuthenticatedFeedStatus _feedStatus = AuthenticatedFeedStatus.Success;
    private uint _generation;
    private int _lastRequestedCount = VideoFeedConstants.DefaultPageSize;

    private CancellationTokenSource? _loadCts;
    private bool _loadedAtLeastOnce;
    private FeedEngineSnapshot? _savedFeedSnapshot;
    private SubscribedChannel? _selectedChannel;

    public SubscriptionsViewModel(
        IAuthenticatedSubscriptionsService subscriptionsService,
        IChannelService channelService,
        ISessionService sessionService,
        Action? openWebLogin = null,
        INativeAuthService? authService = null)
        : this(subscriptionsService, channelService, sessionService, false, openWebLogin, authService)
    {
    }

    public SubscriptionsViewModel(
        IAuthenticatedSubscriptionsService subscriptionsService,
        IChannelService channelService,
        ISessionService sessionService,
        bool subscribeSessionEvents,
        Action? openWebLogin = null,
        INativeAuthService? authService = null)
    {
        _subscriptionsService = subscriptionsService ?? throw new ArgumentNullException(nameof(subscriptionsService));
        _channelService = channelService ?? throw new ArgumentNullException(nameof(channelService));
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _openWebLogin = openWebLogin;
        _authService = authService;

        _engine = new PagedFeedEngine(
            FetchNextPageAsync,
            (_, _, _) => MapState(State, _openWebLogin, _authService).Status,
            defaultTitle: "Subscriptions");
        _engine.EngineStateChanged += (_, _) => UpdateViewState();

        if (subscribeSessionEvents)
            _sessionService.SessionChanged += OnSessionChanged;

        if (!IsSessionActive())
            State = SignedOutState();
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

    public bool HasMore => State.HasMore;
    VideoListPresentationState IVideoListSource.State => MapState(State, _openWebLogin, _authService);

    event EventHandler<VideoListPresentationState>? IVideoListSource.StateChanged
    {
        add => VideoListStateChanged += value;
        remove => VideoListStateChanged -= value;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelPendingLocked();
        }

        _sessionService.SessionChanged -= OnSessionChanged;
        _engine.Dispose();
    }

    public async Task RefreshAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lastRequestedCount = Math.Max(count, 1);

        if (!IsSessionActive())
        {
            ResetSignedOutState();
            return;
        }

        var (gen, ct) = BeginOperation();
        State = State with { IsLoading = true, Summary = string.Empty };

        try
        {
            SubscribedChannel? activeChannel;
            lock (_lock)
            {
                activeChannel = _selectedChannel;
            }

            if (activeChannel is not null)
            {
                var channelsResult = await _subscriptionsService.LoadSubscribedChannelsAsync(ct).ConfigureAwait(false);
                if (!IsCurrent(gen, ct)) return;
                lock (_lock)
                {
                    _channels.Clear();
                    _channels.AddRange(channelsResult.Channels);
                    _loadedAtLeastOnce = true;
                }

                await LoadChannelUploadsAsync(activeChannel, _lastRequestedCount, gen, ct).ConfigureAwait(false);
                return;
            }

            var channelsTask = _subscriptionsService.LoadSubscribedChannelsAsync(ct);
            var feedTask = _subscriptionsService.LoadFirstFeedPageAsync(_lastRequestedCount, ct);
            await Task.WhenAll(channelsTask, feedTask).ConfigureAwait(false);
            if (!IsCurrent(gen, ct)) return;

            var channelsRes = await channelsTask.ConfigureAwait(false);
            var feedRes = await feedTask.ConfigureAwait(false);
            if (!IsCurrent(gen, ct)) return;

            var feedSuccess = feedRes.Status is AuthenticatedFeedStatus.Success or AuthenticatedFeedStatus.Empty;
            lock (_lock)
            {
                _channels.Clear();
                _channels.AddRange(channelsRes.Channels);
                _feedStatus = feedRes.Status;
                _loadedAtLeastOnce = true;
            }

            _engine.SetVideos(
                feedRes.FeedPage.Videos,
                feedRes.FeedPage.ContinuationToken,
                !string.IsNullOrEmpty(feedRes.FeedPage.ContinuationToken),
                statusMessage: feedRes.StatusMessage,
                isSuccess: feedSuccess);
            lock (_lock)
            {
                _savedFeedSnapshot = _engine.CaptureSnapshot();
            }

            UpdateViewState();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to refresh subscriptions");
            if (!IsCurrent(gen, ct)) return;
            State = State with
            {
                IsLoading = false,
                HasMore = false,
                Status = AuthenticatedFeedStatus.TemporaryBackendFailure,
                Summary = SessionGate.SubscriptionsErrorMessage,
                IsSuccess = false
            };
        }
    }

    public Task LoadMoreAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State.IsLoading || State.IsLoadingMore || !State.HasMore)
            return Task.CompletedTask;

        _lastRequestedCount = Math.Max(count, 1);
        return _engine.LoadMoreAsync(count);
    }

    private event EventHandler<VideoListPresentationState>? VideoListStateChanged;
    public event EventHandler<SubscriptionsViewState>? StateChanged;

    public Task LoadAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State.IsLoading || State.IsLoadingMore ||
            (_loadedAtLeastOnce && !SessionGate.IsAuthInvalid(State.Status) &&
             (State.Videos.Count > 0 || State.Channels.Count > 0 || State.IsSuccess)))
            return Task.CompletedTask;

        return RefreshAsync(count);
    }

    public async Task SelectChannelAsync(SubscribedChannel? channel, int batchSize = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (channel is null)
        {
            FeedEngineSnapshot? feedSnapshot;
            lock (_lock)
            {
                if (_selectedChannel is null) return;
                CancelPendingLocked();
                _selectedChannel = null;
                feedSnapshot = _savedFeedSnapshot;
            }

            if (feedSnapshot is not null)
                _engine.RestoreSnapshot(feedSnapshot);
            else
                _engine.Reset();
            UpdateViewState();
            return;
        }

        lock (_lock)
        {
            if (_selectedChannel is { } current &&
                (ReferenceEquals(current, channel) ||
                 (!string.IsNullOrWhiteSpace(channel.Id) && current.Id == channel.Id) ||
                 (!string.IsNullOrWhiteSpace(channel.Url) && current.Url == channel.Url)))
                return;

            if (_selectedChannel is null)
                _savedFeedSnapshot = _engine.CaptureSnapshot();
            _selectedChannel = channel;
        }

        var pageSize = Math.Max(batchSize, 1);
        var inMemoryMatches = GetFeedVideosForChannel(channel);
        var loadingMsg = inMemoryMatches.Count == 0 ? $"Loading {channel.Title} uploads…" : string.Empty;

        _engine.SetVideos(inMemoryMatches, null, true, statusMessage: loadingMsg, isSuccess: true);
        State = State with
        {
            SelectedChannel = channel,
            Videos = inMemoryMatches,
            IsLoading = inMemoryMatches.Count == 0,
            IsLoadingMore = inMemoryMatches.Count > 0,
            HasMore = true,
            Status = AuthenticatedFeedStatus.Success,
            Summary = loadingMsg,
            IsSuccess = true
        };

        var (gen, ct) = BeginOperation();
        try
        {
            await LoadChannelUploadsAsync(channel, pageSize, gen, ct, inMemoryMatches).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load background channel uploads");
            if (!IsCurrent(gen, ct) || !ReferenceEquals(_selectedChannel, channel)) return;
            _engine.SetVideos(inMemoryMatches, null, false,
                statusMessage: "Failed to load channel uploads.", isSuccess: inMemoryMatches.Count > 0);
            UpdateViewState();
        }
    }

    private async Task LoadChannelUploadsAsync(
        SubscribedChannel channel, int pageSize, uint gen, CancellationToken ct,
        IReadOnlyList<VideoSummary>? seedVideos = null)
    {
        var baseVideos = seedVideos ?? GetFeedVideosForChannel(channel);
        var page = await _channelService.GetChannelAsync(
            channel.Url, channel.Title, ChannelVideoSort.Newest, null, pageSize, ct).ConfigureAwait(false);

        if (!IsCurrent(gen, ct) || !ReferenceEquals(_selectedChannel, channel)) return;

        List<VideoSummary> merged = [.. baseVideos];
        if (page.IsSuccess)
        {
            var seen = new HashSet<string>(baseVideos.Select(static v => v.Id), StringComparer.Ordinal);
            foreach (var v in page.Videos)
                if (seen.Add(v.Id))
                    merged.Add(v);
        }

        _engine.SetVideos(
            merged,
            page.IsSuccess ? page.NextContinuationToken : null,
            page.IsSuccess && !string.IsNullOrEmpty(page.NextContinuationToken),
            statusMessage: page.IsSuccess ? string.Empty : page.StatusMessage ?? "Could not load channel uploads.",
            isSuccess: page.IsSuccess || merged.Count > 0);
        UpdateViewState();
    }

    private async Task<FeedPageResult> FetchNextPageAsync(string? token, int count, CancellationToken ct)
    {
        SubscribedChannel? selected;
        uint gen;
        lock (_lock)
        {
            selected = _selectedChannel;
            gen = _generation;
        }

        if (selected is not null)
        {
            var page = await _channelService.GetChannelAsync(
                selected.Url, selected.Title, ChannelVideoSort.Newest, token, count, ct).ConfigureAwait(false);
            return new FeedPageResult(page.Videos, page.IsSuccess ? page.NextContinuationToken : null,
                page.IsSuccess, page.StatusMessage);
        }

        var res = token is null
            ? await _subscriptionsService.LoadFirstFeedPageAsync(count, ct).ConfigureAwait(false)
            : await _subscriptionsService.LoadNextFeedPageAsync(count, ct).ConfigureAwait(false);

        var ok = res.Status is AuthenticatedFeedStatus.Success or AuthenticatedFeedStatus.Empty;
        lock (_lock)
        {
            if (gen == _generation && !_disposed && !ct.IsCancellationRequested && IsSessionActive())
                _feedStatus = res.Status;
        }

        return new FeedPageResult(
            res.FeedPage.Videos,
            ok ? res.FeedPage.ContinuationToken : null,
            ok,
            res.StatusMessage);
    }

    private void UpdateViewState()
    {
        var engineState = _engine.EngineState;
        List<SubscribedChannel> channelsSnapshot;
        SubscribedChannel? selected;
        AuthenticatedFeedStatus feedStatus;
        lock (_lock)
        {
            channelsSnapshot = [.. _channels];
            selected = _selectedChannel;
            feedStatus = _feedStatus;
            if (selected is null && !engineState.IsLoading && !engineState.IsLoadingMore)
                _savedFeedSnapshot = _engine.CaptureSnapshot();
        }

        var status = selected is not null
            ? engineState.IsSuccess ? AuthenticatedFeedStatus.Success : AuthenticatedFeedStatus.TemporaryBackendFailure
            : feedStatus;

        State = new SubscriptionsViewState(
            channelsSnapshot, selected, engineState.Videos, engineState.IsLoading, engineState.IsLoadingMore,
            engineState.HasMore, status, engineState.StatusMessage ?? string.Empty,
            engineState.IsSuccess, engineState.PaginationError);
    }

    private List<VideoSummary> GetFeedVideosForChannel(SubscribedChannel channel)
    {
        FeedEngineSnapshot? snap;
        lock (_lock)
        {
            snap = _savedFeedSnapshot;
        }

        return snap is null ? [] : [.. snap.Videos.Where(v => IsMatchingChannel(v, channel))];
    }

    private static bool IsMatchingChannel(VideoSummary video, SubscribedChannel channel)
    {
        if (video.Channels.Count > 0)
            foreach (var c in video.Channels.AsSpan())
                if (IsMatchingChannelIdentity(c.Url, c.Name, channel))
                    return true;

        return IsMatchingChannelIdentity(video.ChannelUrl, video.ChannelName, channel);
    }

    private static bool IsMatchingChannelIdentity(string? videoUrl, string? videoName, SubscribedChannel channel)
    {
        if (!string.IsNullOrWhiteSpace(videoUrl) && !string.IsNullOrWhiteSpace(channel.Url))
        {
            static string TrimVideos(string u)
            {
                return u.TrimEnd('/') is var t && t.EndsWith("/videos", StringComparison.OrdinalIgnoreCase)
                    ? t[..^7]
                    : t;
            }

            if (string.Equals(TrimVideos(videoUrl), TrimVideos(channel.Url), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(channel.Id) && !string.IsNullOrWhiteSpace(videoUrl) &&
            videoUrl.Contains(channel.Id, StringComparison.OrdinalIgnoreCase))
            return true;

        return !string.IsNullOrWhiteSpace(videoName) && !string.IsNullOrWhiteSpace(channel.Title) &&
               string.Equals(videoName, channel.Title, StringComparison.OrdinalIgnoreCase);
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
            ResetSignedOutState();
        }
    }

    private void ResetSignedOutState()
    {
        lock (_lock)
        {
            CancelPendingLocked();
            _channels.Clear();
            _selectedChannel = null;
            _savedFeedSnapshot = null;
            _loadedAtLeastOnce = false;
        }

        _engine.Reset();
        State = SignedOutState();
    }

    private static SubscriptionsViewState SignedOutState()
    {
        return new SubscriptionsViewState(
            [], null, [], false, false, false,
            AuthenticatedFeedStatus.AuthenticationRequired, SessionGate.SubscriptionsSignedOutMessage, false);
    }

    private (uint Generation, CancellationToken Token) BeginOperation()
    {
        lock (_lock)
        {
            CancelPendingLocked();
            _loadCts = new CancellationTokenSource();
            return (++_generation, _loadCts.Token);
        }
    }

    private void CancelPendingLocked()
    {
        ++_generation;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private bool IsCurrent(uint gen, CancellationToken ct)
    {
        lock (_lock)
        {
            return !_disposed && !ct.IsCancellationRequested && gen == _generation;
        }
    }

    private static VideoListPresentationState MapState(
        SubscriptionsViewState state, Action? openWebLogin, INativeAuthService? authService)
    {
        var paginationError = string.IsNullOrWhiteSpace(state.PaginationError)
            ? null
            : "YouTube couldn’t load more subscription videos. Try again in a moment.";

        VideoListStatus status;
        if (state.Status is AuthenticatedFeedStatus.AuthenticationRequired
            or AuthenticatedFeedStatus.AuthenticationRejected)
        {
            var rejected = state.Status == AuthenticatedFeedStatus.AuthenticationRejected;
            var action = authService is not null
                ? () => authService.StartAuthAsync().FireAndForget(Logger)
                : openWebLogin;
            status = new VideoListStatus(
                SessionGate.SubscriptionsSignedOutTitle,
                rejected ? SessionGate.SessionNoLongerValidMessage : SessionGate.SubscriptionsSignedOutMessage,
                "avatar-default-symbolic", false,
                rejected ? SessionGate.SignInAgainActionLabel : SessionGate.SignInActionLabel,
                action);
        }
        else if (state.Status == AuthenticatedFeedStatus.TemporaryBackendFailure || !state.IsSuccess)
        {
            status = new VideoListStatus(
                SessionGate.SubscriptionsErrorTitle, SessionGate.SubscriptionsErrorMessage, "network-error-symbolic",
                true);
        }
        else if (state.Videos.Count == 0)
        {
            status = state.SelectedChannel is not null
                ? new VideoListStatus("No videos found", $"No videos found for {state.SelectedChannel.Title}.",
                    "video-x-generic-symbolic")
                : new VideoListStatus(SessionGate.SubscriptionsEmptyTitle, SessionGate.SubscriptionsEmptyMessage,
                    "subscriptions-symbolic");
        }
        else
        {
            status = new VideoListStatus("Subscriptions", string.Empty, "subscriptions-symbolic");
        }

        return new VideoListPresentationState(
            state.Videos, state.IsLoading, state.IsLoadingMore, status, PaginationError: paginationError);
    }
}