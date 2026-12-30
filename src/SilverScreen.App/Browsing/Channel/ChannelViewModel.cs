using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Queue;

namespace SilverScreen.Browsing.Channel;

public enum ChannelSection
{
    Videos,
    Playlists,
    Live,
    Posts,
    Channels
}

public sealed record ChannelViewState(
    string? Url,
    string Name,
    string? Description,
    string? AvatarUrl,
    long? SubscriberCount,
    IReadOnlyList<VideoSummary> Videos,
    ChannelVideoSort Sort,
    string Summary,
    bool IsLoading,
    bool IsSuccess,
    bool IsLoadingMore = false,
    bool HasMore = false,
    string? ChannelId = null,
    bool IsSubscribed = false,
    bool IsSubscriptionBusy = false,
    string? BannerUrl = null,
    string? Handle = null,
    ChannelSection ActiveSection = ChannelSection.Videos,
    bool OfflineOnly = false)
{
    public static ChannelViewState Empty { get; } = new(null, string.Empty, null, null, null, [],
        ChannelVideoSort.Newest, string.Empty, false, true);
}

public sealed record ChannelNavigationArgs(
    string Url,
    string? Name = null,
    ChannelSection InitialSection = ChannelSection.Videos);

public sealed record ChannelNavigationState(
    string? Url,
    string Name,
    string? Description,
    string? AvatarUrl,
    long? SubscriberCount,
    ChannelVideoSort Sort,
    FeedEngineSnapshot Feed,
    string? ChannelId = null,
    bool IsSubscribed = false,
    string? BannerUrl = null,
    string? Handle = null,
    ChannelSection ActiveSection = ChannelSection.Videos,
    bool OfflineOnly = false);

public sealed class ChannelViewModel : ObservableObject, IVideoListSource
{
    private static readonly ILogger Logger = Log.ForContext<ChannelViewModel>();
    private readonly IChannelService _channelService;
    private readonly PagedFeedEngine _engine;
    private readonly ILibraryService? _libraryService;
    private readonly Lock _lock = new();
    private readonly INotificationService? _notificationService;
    private readonly IQueueService? _queueService;
    private readonly ISessionService? _sessionService;
    private long _channelGeneration;
    private bool _disposed;
    private ChannelMeta _meta = ChannelMeta.Empty;
    private EventHandler<VideoListPresentationState>? _videoListStateChanged;

    public ChannelViewModel(
        IChannelService channelService,
        ISessionService? sessionService = null,
        INotificationService? notificationService = null,
        ILibraryService? libraryService = null,
        IQueueService? queueService = null)
    {
        _channelService = channelService ?? throw new ArgumentNullException(nameof(channelService));
        _sessionService = sessionService;
        _notificationService = notificationService;
        _libraryService = libraryService;
        _queueService = queueService;

        _engine = new PagedFeedEngine(
            FetchChannelPageAsync,
            static (_, _, state) => MapStatus(state),
            defaultTitle: "Channel");

        _engine.EngineStateChanged += OnEngineStateChanged;
        _engine.StateChanged += OnEnginePresentationStateChanged;
        if (_libraryService is not null)
            _libraryService.LibraryChanged += OnLibraryChanged;
    }

    public ChannelViewState State
    {
        get;
        private set
        {
            var previous = field;
            field = value;
            OnPropertyChanged();
            if (!string.Equals(previous.AvatarUrl, value.AvatarUrl, StringComparison.Ordinal))
                OnPropertyChanged(nameof(AvatarUrl));
            if (!string.Equals(previous.BannerUrl, value.BannerUrl, StringComparison.Ordinal))
                OnPropertyChanged(nameof(BannerUrl));
            StateChanged?.Invoke(this, value);
        }
    } = ChannelViewState.Empty;

    public string? AvatarUrl => State.AvatarUrl;
    public string? BannerUrl => State.BannerUrl;
    public bool HasMore => State is { OfflineOnly: false, HasMore: true };

    VideoListPresentationState IVideoListSource.State => BuildPresentationState(_engine.State);

    event EventHandler<VideoListPresentationState>? IVideoListSource.StateChanged
    {
        add => _videoListStateChanged += value;
        remove => _videoListStateChanged -= value;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_libraryService is not null) _libraryService.LibraryChanged -= OnLibraryChanged;
        _engine.StateChanged -= OnEnginePresentationStateChanged;
        _engine.EngineStateChanged -= OnEngineStateChanged;
        _engine.Dispose();
    }

    public Task RefreshAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        return State.Url is null ? Task.CompletedTask : LoadAsync(State.Url, State.Name, State.Sort, count);
    }

    public Task LoadMoreAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _engine.LoadMoreAsync(count);
    }

    public event EventHandler<ChannelViewState>? StateChanged;

    public async Task OpenChannelAsync(string channelUrl, string fallbackName,
        int count = VideoFeedConstants.DefaultPageSize, ChannelSection initialSection = ChannelSection.Videos)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelUrl);
        if (channelUrl.Contains("UC0000000000000000000000", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Warning("Cannot open channel with dummy placeholder ID");
            return;
        }

        await LoadAsync(channelUrl, fallbackName, ChannelVideoSort.Newest, count, initialSection).ConfigureAwait(false);
    }

    public Task SetSortSelection(uint selected, int count = VideoFeedConstants.DefaultPageSize)
    {
        var sort = selected switch
        {
            0 => ChannelVideoSort.Newest,
            1 => ChannelVideoSort.Oldest,
            2 => ChannelVideoSort.Popular,
            _ => throw new ArgumentOutOfRangeException(nameof(selected), selected, null)
        };
        return State.Url is null ? Task.CompletedTask : LoadAsync(State.Url, State.Name, sort, count);
    }

    public void SetActiveSection(ChannelSection section)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_lock)
        {
            if (_meta.ActiveSection == section) return;
            _meta = _meta with { ActiveSection = section };
        }

        State = State with { ActiveSection = section };
    }

    public void SetOfflineOnly(bool offlineOnly)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_lock)
        {
            if (_meta.OfflineOnly == offlineOnly) return;
            _meta = _meta with { OfflineOnly = offlineOnly };
        }

        State = State with { OfflineOnly = offlineOnly };
        _videoListStateChanged?.Invoke(this, BuildPresentationState(_engine.State));
    }

    public void QueueLatestUploads()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_queueService is null) return;

        var videos = State.Videos;
        if (videos.Count == 0)
        {
            _notificationService?.ShowToast("No videos loaded to queue.");
            return;
        }

        foreach (var video in videos)
            _queueService.Add(video);
        _notificationService?.ShowToast(
            $"Added {videos.Count} video{(videos.Count == 1 ? string.Empty : "s")} to Watch Queue");
    }

    public ChannelNavigationState CaptureNavigationState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ChannelMeta m;
        lock (_lock)
        {
            m = _meta;
        }

        return new ChannelNavigationState(
            m.Url, m.Name, m.Description, m.AvatarUrl, m.SubscriberCount, m.Sort,
            _engine.CaptureSnapshot(), m.ChannelId, m.IsSubscribed, m.BannerUrl, m.Handle, m.ActiveSection,
            m.OfflineOnly);
    }

    public void RestoreNavigationState(ChannelNavigationState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_lock)
        {
            _meta = new ChannelMeta(s.Url, s.ChannelId, s.Name, s.Description, s.AvatarUrl, s.BannerUrl, s.Handle,
                s.SubscriberCount, s.Sort, s.IsSubscribed, false, s.ActiveSection, s.OfflineOnly);
            _channelGeneration++;
        }

        _engine.SetLoadingMessage(null);
        _engine.RestoreSnapshot(s.Feed);
    }

    public async Task ToggleSubscriptionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
        {
            _notificationService?.ShowToast("Sign in to subscribe to channels.");
            return;
        }

        string target, channelName;
        bool currentlySubscribed;
        long generation;
        lock (_lock)
        {
            if (_meta.IsSubscriptionBusy || string.IsNullOrWhiteSpace(_meta.Url) || !State.IsSuccess)
                return;

            target = !string.IsNullOrWhiteSpace(_meta.ChannelId) ? _meta.ChannelId : _meta.Url!;
            channelName = string.IsNullOrWhiteSpace(_meta.Name) ? "channel" : _meta.Name;
            currentlySubscribed = _meta.IsSubscribed;
            generation = _channelGeneration;
            _meta = _meta with { IsSubscribed = !currentlySubscribed, IsSubscriptionBusy = true };
        }

        State = State with { IsSubscribed = !currentlySubscribed, IsSubscriptionBusy = true };

        ChannelSubscriptionResult result;
        try
        {
            result = currentlySubscribed
                ? await _channelService.UnsubscribeAsync(target, cancellationToken).ConfigureAwait(false)
                : await _channelService.SubscribeAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                _meta = generation == _channelGeneration
                    ? _meta with { IsSubscribed = currentlySubscribed, IsSubscriptionBusy = false }
                    : _meta with { IsSubscriptionBusy = false };
            }

            State = State with
            {
                IsSubscribed = generation == _channelGeneration ? currentlySubscribed : State.IsSubscribed,
                IsSubscriptionBusy = false
            };
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Unexpected error updating channel subscription");
            result = new ChannelSubscriptionResult(false, currentlySubscribed,
                currentlySubscribed ? "Could not unsubscribe from channel." : "Could not subscribe to channel.");
        }

        ChannelMeta after;
        lock (_lock)
        {
            if (generation == _channelGeneration)
                _meta = _meta with
                {
                    IsSubscriptionBusy = false,
                    IsSubscribed = result.IsSuccess ? result.IsSubscribed : currentlySubscribed,
                    ChannelId = result.IsSuccess && !string.IsNullOrWhiteSpace(result.ChannelId)
                        ? result.ChannelId
                        : _meta.ChannelId
                };
            else
                _meta = _meta with { IsSubscriptionBusy = false };
            after = _meta;
        }

        State = State with
        {
            IsSubscribed = generation == _channelGeneration ? after.IsSubscribed : State.IsSubscribed,
            IsSubscriptionBusy = false,
            ChannelId = generation == _channelGeneration ? after.ChannelId : State.ChannelId
        };

        if (result.IsSuccess)
            _notificationService?.ShowToast(result.IsSubscribed
                ? $"Subscribed to “{channelName}”"
                : $"Unsubscribed from “{channelName}”");
        else if (!string.IsNullOrWhiteSpace(result.Message))
            _notificationService?.ShowToast(result.Message);
    }

    private async Task LoadAsync(string channelUrl, string fallbackName, ChannelVideoSort sort,
        int count = VideoFeedConstants.DefaultPageSize, ChannelSection? initialSection = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool identityChanged;
        lock (_lock)
        {
            var urlChanged = !string.Equals(_meta.Url, channelUrl, StringComparison.Ordinal);
            identityChanged = urlChanged || _meta.Sort != sort;
            if (urlChanged)
            {
                _meta = ChannelMeta.Empty with
                {
                    Url = channelUrl,
                    Name = fallbackName,
                    Sort = sort,
                    ActiveSection = initialSection ?? ChannelSection.Videos
                };
                _channelGeneration++;
            }
            else
            {
                _meta = _meta with
                {
                    Url = channelUrl,
                    Name = fallbackName,
                    Sort = sort,
                    ActiveSection = initialSection ?? _meta.ActiveSection
                };
            }
        }

        if (identityChanged) _engine.Reset();
        _engine.SetLoadingMessage(null);
        await _engine.RefreshAsync(count).ConfigureAwait(false);
    }

    private async Task<FeedPageResult> FetchChannelPageAsync(string? token, int count, CancellationToken ct)
    {
        ChannelMeta m;
        long requestGeneration;
        lock (_lock)
        {
            m = _meta;
            requestGeneration = _channelGeneration;
        }

        if (m.Url is null)
            return FeedPageResult.Empty;

        var page = await _channelService.GetChannelAsync(m.Url, m.Name, m.Sort, token, count, ct).ConfigureAwait(false);
        if (!page.IsSuccess)
            return new FeedPageResult(page.Videos, null, false, page.StatusMessage);

        lock (_lock)
        {
            if (ct.IsCancellationRequested || requestGeneration != _channelGeneration)
                return new FeedPageResult(page.Videos, page.NextContinuationToken, true, page.StatusMessage);

            var isFirst = token is null;
            _meta = _meta with
            {
                Url = !string.IsNullOrWhiteSpace(page.Url) ? page.Url : _meta.Url,
                ChannelId = !string.IsNullOrWhiteSpace(page.ChannelId) ? page.ChannelId : _meta.ChannelId,
                IsSubscribed = page.IsSubscribed ?? _meta.IsSubscribed,
                Name = isFirst || !string.IsNullOrWhiteSpace(page.Name) ? page.Name : _meta.Name,
                Description = isFirst || !string.IsNullOrWhiteSpace(page.Description)
                    ? page.Description
                    : _meta.Description,
                AvatarUrl =
                isFirst || !string.IsNullOrWhiteSpace(page.AvatarUrl) ? page.AvatarUrl : _meta.AvatarUrl,
                BannerUrl =
                isFirst || !string.IsNullOrWhiteSpace(page.BannerUrl) ? page.BannerUrl : _meta.BannerUrl,
                Handle = isFirst || !string.IsNullOrWhiteSpace(page.Handle) ? page.Handle : _meta.Handle,
                SubscriberCount = isFirst || page.SubscriberCount.HasValue
                    ? page.SubscriberCount
                    : _meta.SubscriberCount
            };
        }

        return new FeedPageResult(page.Videos, page.NextContinuationToken, true, page.StatusMessage);
    }

    private void OnEngineStateChanged(object? sender, FeedEngineState state)
    {
        ChannelMeta m;
        lock (_lock)
        {
            m = _meta;
        }

        var summary = state.IsLoading
            ? $"Loading {m.Name}…"
            : state.IsLoadingMore
                ? "Loading more videos…"
                : !state.IsSuccess || state.LastError != null
                    ? "Could not load channel."
                    : state.StatusMessage ??
                      $"Showing {state.Videos.Count} video{(state.Videos.Count == 1 ? string.Empty : "s")} from {m.Name}.";

        State = new ChannelViewState(
            m.Url, m.Name, m.Description, m.AvatarUrl, m.SubscriberCount,
            state.Videos, m.Sort, summary, state.IsLoading,
            state is { IsSuccess: true, LastError: null },
            state.IsLoadingMore, state.HasMore, m.ChannelId, m.IsSubscribed, m.IsSubscriptionBusy,
            m.BannerUrl, m.Handle, m.ActiveSection, m.OfflineOnly);
    }

    private void OnEnginePresentationStateChanged(object? sender, VideoListPresentationState state)
    {
        _videoListStateChanged?.Invoke(this, BuildPresentationState(state));
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        bool offlineOnly;
        lock (_lock)
        {
            offlineOnly = _meta.OfflineOnly;
        }

        if (offlineOnly && !_disposed)
            _videoListStateChanged?.Invoke(this, BuildPresentationState(_engine.State));
    }

    private VideoListPresentationState BuildPresentationState(VideoListPresentationState source)
    {
        bool offlineOnly;
        lock (_lock)
        {
            offlineOnly = _meta.OfflineOnly;
        }

        if (!offlineOnly || source.IsLoading)
            return source;

        var filtered = _libraryService is null
            ? Array.Empty<VideoSummary>()
            : source.Videos.Where(v => _libraryService.ContainsPlayable(v.Id)).ToArray();

        var status = filtered.Length == 0
            ? new VideoListStatus(
                "No offline videos",
                "None of the loaded videos from this channel are saved for offline playback.",
                "folder-download-symbolic",
                ActionLabel: "Show all videos",
                Action: () => SetOfflineOnly(false))
            : source.Status;

        return source with { Videos = filtered, IsLoadingMore = false, Status = status };
    }

    private static VideoListStatus MapStatus(FeedEngineState state)
    {
        return !state.IsSuccess || state.LastError != null
            ? new VideoListStatus("Could not load channel",
                "YouTube couldn’t load this channel. Try again in a moment.", "network-error-symbolic", true)
            : new VideoListStatus("No videos found",
                "This channel does not have any public videos available right now.", "applications-internet-symbolic");
    }

    private sealed record ChannelMeta(
        string? Url,
        string? ChannelId,
        string Name,
        string? Description,
        string? AvatarUrl,
        string? BannerUrl,
        string? Handle,
        long? SubscriberCount,
        ChannelVideoSort Sort,
        bool IsSubscribed,
        bool IsSubscriptionBusy,
        ChannelSection ActiveSection,
        bool OfflineOnly)
    {
        public static ChannelMeta Empty { get; } = new(null, null, string.Empty, null, null, null, null, null,
            ChannelVideoSort.Newest, false, false, ChannelSection.Videos, false);
    }
}