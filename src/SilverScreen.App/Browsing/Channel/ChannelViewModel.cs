using System.ComponentModel;
using System.Runtime.CompilerServices;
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

public sealed class ChannelViewModel : INotifyPropertyChanged, IVideoListSource
{
    private static readonly ILogger Logger = Log.ForContext<ChannelViewModel>();
    private readonly IChannelService _channelService;
    private readonly PagedFeedEngine _engine;
    private readonly ILibraryService? _libraryService;
    private readonly Lock _lock = new();
    private readonly INotificationService? _notificationService;
    private readonly IQueueService? _queueService;
    private readonly ISessionService? _sessionService;
    private ChannelSection _activeSection = ChannelSection.Videos;
    private string? _avatarUrl;
    private string? _bannerUrl;
    private long _channelGeneration;
    private string? _channelId;
    private string? _description;
    private bool _disposed;
    private string? _handle;
    private bool _isSubscribed;
    private bool _isSubscriptionBusy;
    private string _name = string.Empty;
    private bool _offlineOnly;
    private ChannelVideoSort _sort = ChannelVideoSort.Newest;
    private long? _subscriberCount;
    private string? _url;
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
            (_, _, state) => MapStatus(state),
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


    public event PropertyChangedEventHandler? PropertyChanged;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_libraryService is not null)
            _libraryService.LibraryChanged -= OnLibraryChanged;
        _engine.StateChanged -= OnEnginePresentationStateChanged;
        _engine.EngineStateChanged -= OnEngineStateChanged;
        _engine.Dispose();
    }

    public bool HasMore => State is { OfflineOnly: false, HasMore: true };

    VideoListPresentationState IVideoListSource.State => BuildPresentationState(_engine.State);

    event EventHandler<VideoListPresentationState>? IVideoListSource.StateChanged
    {
        add => _videoListStateChanged += value;
        remove => _videoListStateChanged -= value;
    }

    public Task RefreshAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        return State.Url is null
            ? Task.CompletedTask
            : LoadAsync(State.Url, State.Name, State.Sort, count);
    }

    public Task LoadMoreAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ThrowIfDisposed();
        return _engine.LoadMoreAsync(count);
    }

    public event EventHandler<ChannelViewState>? StateChanged;

    public async Task OpenChannelAsync(string channelUrl, string fallbackName,
        int count = VideoFeedConstants.DefaultPageSize,
        ChannelSection initialSection = ChannelSection.Videos)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelUrl);
        if (channelUrl.Contains("UC0000000000000000000000", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Warning("Cannot open channel with dummy placeholder ID");
            return;
        }

        await LoadAsync(channelUrl, fallbackName, ChannelVideoSort.Newest, count, initialSection)
            .ConfigureAwait(false);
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
        return SetSortAsync(sort, count);
    }

    private Task SetSortAsync(ChannelVideoSort sort, int count = VideoFeedConstants.DefaultPageSize)
    {
        return State.Url is null ? Task.CompletedTask : LoadAsync(State.Url, State.Name, sort, count);
    }

    public void SetActiveSection(ChannelSection section)
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            if (_activeSection == section)
                return;
            _activeSection = section;
        }

        State = State with { ActiveSection = section };
    }

    public void SetOfflineOnly(bool offlineOnly)
    {
        ThrowIfDisposed();
        lock (_lock)
        {
            if (_offlineOnly == offlineOnly)
                return;
            _offlineOnly = offlineOnly;
        }

        State = State with { OfflineOnly = offlineOnly };
        _videoListStateChanged?.Invoke(this, BuildPresentationState(_engine.State));
    }

    public void QueueLatestUploads()
    {
        ThrowIfDisposed();
        if (_queueService is null)
            return;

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
        ThrowIfDisposed();
        lock (_lock)
        {
            return new ChannelNavigationState(
                _url,
                _name,
                _description,
                _avatarUrl,
                _subscriberCount,
                _sort,
                _engine.CaptureSnapshot(),
                _channelId,
                _isSubscribed,
                _bannerUrl,
                _handle,
                _activeSection,
                _offlineOnly);
        }
    }

    public void RestoreNavigationState(ChannelNavigationState navigationState)
    {
        ArgumentNullException.ThrowIfNull(navigationState);
        ThrowIfDisposed();
        lock (_lock)
        {
            _url = navigationState.Url;
            _channelId = navigationState.ChannelId;
            _name = navigationState.Name;
            _description = navigationState.Description;
            _avatarUrl = navigationState.AvatarUrl;
            _bannerUrl = navigationState.BannerUrl;
            _handle = navigationState.Handle;
            _subscriberCount = navigationState.SubscriberCount;
            _sort = navigationState.Sort;
            _isSubscribed = navigationState.IsSubscribed;
            _activeSection = navigationState.ActiveSection;
            _offlineOnly = navigationState.OfflineOnly;
            _isSubscriptionBusy = false;
            _channelGeneration++;
        }

        _engine.SetLoadingMessage(null);
        _engine.RestoreSnapshot(navigationState.Feed);
    }

    public async Task ToggleSubscriptionAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
        {
            _notificationService?.ShowToast("Sign in to subscribe to channels.");
            return;
        }

        string? target;
        string channelName;
        bool currentlySubscribed;
        long generation;

        lock (_lock)
        {
            if (_isSubscriptionBusy || string.IsNullOrWhiteSpace(_url) || !State.IsSuccess)
                return;

            target = !string.IsNullOrWhiteSpace(_channelId) ? _channelId : _url;
            channelName = string.IsNullOrWhiteSpace(_name) ? "channel" : _name;
            currentlySubscribed = _isSubscribed;
            generation = _channelGeneration;
            _isSubscriptionBusy = true;
        }

        var optimisticSubscribed = !currentlySubscribed;
        lock (_lock)
        {
            _isSubscribed = optimisticSubscribed;
        }

        State = State with { IsSubscribed = optimisticSubscribed, IsSubscriptionBusy = true };

        ChannelSubscriptionResult result;
        try
        {
            result = currentlySubscribed
                ? await _channelService.UnsubscribeAsync(target!, cancellationToken).ConfigureAwait(false)
                : await _channelService.SubscribeAsync(target!, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            bool restoredSubscribed;
            lock (_lock)
            {
                _isSubscriptionBusy = false;
                if (generation == _channelGeneration)
                    _isSubscribed = currentlySubscribed;
                restoredSubscribed = generation == _channelGeneration ? _isSubscribed : State.IsSubscribed;
            }

            State = State with { IsSubscribed = restoredSubscribed, IsSubscriptionBusy = false };
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Unexpected error updating channel subscription");
            result = new ChannelSubscriptionResult(false, currentlySubscribed,
                currentlySubscribed ? "Could not unsubscribe from channel." : "Could not subscribe to channel.");
        }

        bool isSubscribedAfter;
        string? channelIdAfter;
        lock (_lock)
        {
            _isSubscriptionBusy = false;
            if (generation == _channelGeneration)
            {
                _isSubscribed = result.IsSuccess ? result.IsSubscribed : currentlySubscribed;
                if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.ChannelId))
                    _channelId = result.ChannelId;
            }

            isSubscribedAfter = generation == _channelGeneration ? _isSubscribed : State.IsSubscribed;
            channelIdAfter = generation == _channelGeneration ? _channelId : State.ChannelId;
        }

        State = State with
        {
            IsSubscribed = isSubscribedAfter,
            IsSubscriptionBusy = false,
            ChannelId = channelIdAfter
        };

        if (result.IsSuccess)
            _notificationService?.ShowToast(result.IsSubscribed
                ? $"Subscribed to “{channelName}”"
                : $"Unsubscribed from “{channelName}”");
        else if (!string.IsNullOrWhiteSpace(result.Message))
            _notificationService?.ShowToast(result.Message);
    }

    private async Task LoadAsync(string channelUrl, string fallbackName, ChannelVideoSort sort,
        int count = VideoFeedConstants.DefaultPageSize,
        ChannelSection? initialSection = null)
    {
        ThrowIfDisposed();
        bool identityChanged;
        lock (_lock)
        {
            var urlChanged = !string.Equals(_url, channelUrl, StringComparison.Ordinal);
            identityChanged = urlChanged || _sort != sort;
            if (urlChanged)
            {
                _channelId = null;
                _description = null;
                _avatarUrl = null;
                _subscriberCount = null;
                _bannerUrl = null;
                _handle = null;
                _isSubscribed = false;
                _isSubscriptionBusy = false;
                _activeSection = initialSection ?? ChannelSection.Videos;
                _offlineOnly = false;
                _channelGeneration++;
            }
            else if (initialSection is { } requestedSection)
            {
                _activeSection = requestedSection;
            }

            _url = channelUrl;
            _name = fallbackName;
            _sort = sort;
        }

        if (identityChanged)
            _engine.Reset();

        _engine.SetLoadingMessage(null);
        await _engine.RefreshAsync(count).ConfigureAwait(false);
    }

    private async Task<FeedPageResult> FetchChannelPageAsync(string? token, int count, CancellationToken ct)
    {
        string? url;
        string name;
        ChannelVideoSort sort;
        long requestGeneration;
        lock (_lock)
        {
            url = _url;
            name = _name;
            sort = _sort;
            requestGeneration = _channelGeneration;
        }

        if (url is null)
            return FeedPageResult.Empty;

        var page = await _channelService.GetChannelAsync(url, name, sort, token, count, ct).ConfigureAwait(false);

        if (!page.IsSuccess)
            return new FeedPageResult(
                page.Videos,
                null,
                page.IsSuccess,
                page.StatusMessage);
        lock (_lock)
        {
            if (ct.IsCancellationRequested || requestGeneration != _channelGeneration)
                return new FeedPageResult(page.Videos, page.NextContinuationToken, page.IsSuccess,
                    page.StatusMessage);

            if (!string.IsNullOrWhiteSpace(page.Url))
                _url = page.Url;
            if (!string.IsNullOrWhiteSpace(page.ChannelId))
                _channelId = page.ChannelId;
            if (page.IsSubscribed is { } isSubscribed)
                _isSubscribed = isSubscribed;

            if (token is null)
            {
                _name = page.Name;
                _description = page.Description;
                _avatarUrl = page.AvatarUrl;
                _bannerUrl = page.BannerUrl;
                _handle = page.Handle;
                _subscriberCount = page.SubscriberCount;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(page.Name))
                    _name = page.Name;
                if (!string.IsNullOrWhiteSpace(page.Description))
                    _description = page.Description;
                if (!string.IsNullOrWhiteSpace(page.AvatarUrl))
                    _avatarUrl = page.AvatarUrl;
                if (!string.IsNullOrWhiteSpace(page.BannerUrl))
                    _bannerUrl = page.BannerUrl;
                if (!string.IsNullOrWhiteSpace(page.Handle))
                    _handle = page.Handle;
                if (page.SubscriberCount.HasValue)
                    _subscriberCount = page.SubscriberCount;
            }
        }

        return new FeedPageResult(
            page.Videos,
            page.IsSuccess ? page.NextContinuationToken : null,
            page.IsSuccess,
            page.StatusMessage);
    }

    private void OnEngineStateChanged(object? sender, FeedEngineState state)
    {
        string? url;
        string? channelId;
        string name;
        string? description;
        string? avatarUrl;
        string? bannerUrl;
        string? handle;
        long? subscriberCount;
        ChannelVideoSort sort;
        bool isSubscribed;
        bool isSubscriptionBusy;
        ChannelSection activeSection;
        bool offlineOnly;

        lock (_lock)
        {
            url = _url;
            channelId = _channelId;
            name = _name;
            description = _description;
            avatarUrl = _avatarUrl;
            bannerUrl = _bannerUrl;
            handle = _handle;
            subscriberCount = _subscriberCount;
            sort = _sort;
            isSubscribed = _isSubscribed;
            isSubscriptionBusy = _isSubscriptionBusy;
            activeSection = _activeSection;
            offlineOnly = _offlineOnly;
        }

        var summary = state.IsLoading
            ? $"Loading {name}…"
            : state.IsLoadingMore
                ? "Loading more videos…"
                : !state.IsSuccess || state.LastError != null
                    ? state.IsLoadingMore ? "Could not load more channel videos." : "Could not load channel."
                    : state.StatusMessage ??
                      $"Showing {state.Videos.Count} video{(state.Videos.Count == 1 ? string.Empty : "s")} from {name}.";

        State = new ChannelViewState(
            url,
            name,
            description,
            avatarUrl,
            subscriberCount,
            state.Videos,
            sort,
            summary,
            state.IsLoading,
            state is { IsSuccess: true, LastError: null },
            state.IsLoadingMore,
            state.HasMore,
            channelId,
            isSubscribed,
            isSubscriptionBusy,
            bannerUrl,
            handle,
            activeSection,
            offlineOnly);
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
            offlineOnly = _offlineOnly;
        }

        if (offlineOnly && !_disposed)
            _videoListStateChanged?.Invoke(this, BuildPresentationState(_engine.State));
    }

    private VideoListPresentationState BuildPresentationState(VideoListPresentationState source)
    {
        bool offlineOnly;
        lock (_lock)
        {
            offlineOnly = _offlineOnly;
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

        return source with
        {
            Videos = filtered,
            IsLoadingMore = false,
            Status = status
        };
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static VideoListStatus MapStatus(FeedEngineState state)
    {
        if (!state.IsSuccess || state.LastError != null)
        {
            const string description = "YouTube couldn’t load this channel. Try again in a moment.";

            return new VideoListStatus(
                "Could not load channel",
                description,
                "network-error-symbolic",
                true);
        }

        const string emptyDescription = "This channel does not have any public videos available right now.";
        return new VideoListStatus(
            "No videos found",
            emptyDescription,
            "applications-internet-symbolic");
    }
}