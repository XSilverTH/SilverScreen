using Adw;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Components;

/// <summary>
///     Virtualized paginated video grid backed by Giral's <see cref="CollectionModel{T,TKey}" />
///     and <c>BindItems(...).Template&lt;VideoCardView&gt;()</c>.
/// </summary>
[View(Composable = true)]
public sealed partial class VideoListView(IVideoListSource source, IThumbnailService? thumbnails = null) : View<Bin>
{
    private const int RowsPerBatch = VideoFeedConstants.RowsPerBatch;
    private const int CardWidthWithMargin = 330;
    private const int ThumbnailPrefetchCount = 12;
    private const int RefreshScrollStabilizationPasses = 3;
    private const int MaxConsecutiveEmptyAutoLoads = 3;
    private static readonly TimeSpan RefreshScrollStabilizationDelay = TimeSpan.FromMilliseconds(16);
    private static readonly ILogger Logger = Log.ForContext<VideoListView>();
    private int _consecutiveEmptyAutoLoads;
    private Action? _currentStatusAction;
    private int _displayedCount;
    private string? _firstDisplayedId;
    private bool _loadMoreCheckPending;
    private long _refreshGeneration;
    private ScopedDelay? _refreshScrollDelay;
    private int _refreshScrollPass;
    private bool _refreshScrollPending;

    private CollectionModel<VideoSummary, string>? _videoModel;

    public ScrolledWindow ScrolledWindow => VideoListScrolledWindow;
    public Adjustment? Vadjustment => IsInitialized ? VideoListScrolledWindow.Vadjustment : null;
    public bool IsLoading => source.State.IsLoading || source.State.IsLoadingMore;

    public event EventHandler<bool>? RefreshLoadingChanged;

    protected override void OnInitialized()
    {
        _videoModel = new CollectionModel<VideoSummary, string>(Lifetime, static v => v.Id);
        ViewBindings.BindItems(VideoListGrid)
            .ItemsSource(_videoModel)
            .Selection(ItemSelectionMode.None)
            .PreserveScroll()
            .Template<VideoCardView>()
            .Connect();

        if (VideoListScrolledWindow.Vadjustment is { } vadj)
        {
            SignalHandler<Adjustment> onScroll = (_, _) => OnScrollValueChanged();
            SignalHandler<Adjustment> onChanged = (_, _) => ScheduleCheckLoadMore();
            vadj.OnValueChanged += onScroll;
            vadj.OnChanged += onChanged;
            Lifetime.OnRetire(() =>
            {
                vadj.OnValueChanged -= onScroll;
                vadj.OnChanged -= onChanged;
            });
        }

        SignalHandler<Widget> onMap = (_, _) => ScheduleCheckLoadMore();
        VideoListScrolledWindow.OnMap += onMap;
        Lifetime.OnRetire(() => VideoListScrolledWindow.OnMap -= onMap);

        source.StateChanged += OnStateChanged;
        Lifetime.OnRetire(() =>
        {
            source.StateChanged -= OnStateChanged;
            RefreshLoadingChanged = null;
        });

        Render(source.State);
    }

    public int GetBatchSize()
    {
        var width = VideoListGrid.GetWidth();
        if (width <= 0)
        {
            var scrolledWidth = VideoListScrolledWindow.GetWidth();
            if (scrolledWidth > 0)
                width = Math.Max(0, scrolledWidth - 48);
        }

        if (width <= 0)
        {
            var widgetWidth = Root.GetWidth();
            if (widgetWidth > 0)
                width = Math.Max(0, widgetWidth - 48);
        }

        if (width <= 0)
            return VideoFeedConstants.DefaultColumns * RowsPerBatch;

        var minColumns = Math.Max(1, (int)VideoListGrid.MinColumns);
        var maxColumns = Math.Max(minColumns, (int)VideoListGrid.MaxColumns);
        var computed = width / CardWidthWithMargin;
        return Math.Clamp(computed, minColumns, maxColumns) * RowsPerBatch;
    }

    public async Task RefreshAsync()
    {
        var generation = ++_refreshGeneration;
        _refreshScrollPending = true;
        _refreshScrollDelay?.Cancel();
        _consecutiveEmptyAutoLoads = 0;

        try
        {
            await source.RefreshAsync(GetBatchSize()).ConfigureAwait(false);
        }
        finally
        {
            ViewAsync.Post(() =>
            {
                if (!IsRetired && generation == _refreshGeneration)
                    ScheduleRefreshScroll(generation);
            });
        }
    }

    private void ScrollToTop()
    {
        if (IsRetired || Vadjustment is not { } vadj)
            return;
        vadj.SetValue(vadj.Lower);
    }

    public void RestoreScrollValue(double value)
    {
        ViewAsync.Idle(() =>
        {
            if (IsRetired || Vadjustment is not { } vadj)
                return;
            var maximum = Math.Max(vadj.Lower, vadj.Upper - vadj.PageSize);
            vadj.SetValue(Math.Clamp(value, vadj.Lower, maximum));
        });
    }

    private void ScheduleRefreshScroll(long generation, bool resetPass = true)
    {
        _refreshScrollDelay?.Cancel();
        if (resetPass)
            _refreshScrollPass = 0;
        _refreshScrollPending = true;

        _refreshScrollDelay = ViewAsync.Delay(RefreshScrollStabilizationDelay, () =>
        {
            if (IsRetired || generation != _refreshGeneration)
                return;

            ScrollToTop();
            if (++_refreshScrollPass < RefreshScrollStabilizationPasses)
            {
                ScheduleRefreshScroll(generation, false);
                return;
            }

            _refreshScrollPending = false;
            ScheduleCheckLoadMore();
        });
    }

    private void OnRetryButtonClicked()
    {
        if (_currentStatusAction is not null)
        {
            _currentStatusAction();
            return;
        }

        RefreshAsync().FireAndForget(Logger);
    }

    private void OnPaginationRetryClicked()
    {
        _consecutiveEmptyAutoLoads = 0;
        source.LoadMoreAsync(GetBatchSize()).FireAndForget(Logger);
    }

    private void OnScrollValueChanged()
    {
        _consecutiveEmptyAutoLoads = 0;
        TryLoadMoreIfNeeded();
    }

    private void ScheduleCheckLoadMore()
    {
        if (IsRetired || _loadMoreCheckPending)
            return;

        _loadMoreCheckPending = true;
        ViewAsync.Idle(() =>
        {
            _loadMoreCheckPending = false;
            if (!IsRetired)
                TryLoadMoreIfNeeded();
        });
    }

    private void TryLoadMoreIfNeeded()
    {
        if (IsRetired || _refreshScrollPending || _displayedCount == 0 ||
            source.State.IsLoading || source.State.IsLoadingMore ||
            !source.HasMore || !string.IsNullOrWhiteSpace(source.State.PaginationError) ||
            _consecutiveEmptyAutoLoads >= MaxConsecutiveEmptyAutoLoads ||
            !VideoListScrolledWindow.GetMapped() ||
            Vadjustment is not { } vadj)
            return;

        var batchSize = GetBatchSize();
        if (!ShouldLoadMore(vadj.Value, vadj.PageSize, vadj.Upper, _displayedCount, batchSize))
            return;

        LoadMoreFromAutoCheckAsync(batchSize, _refreshGeneration).FireAndForget(Logger);
    }

    private async Task LoadMoreFromAutoCheckAsync(int batchSize, long refreshGeneration)
    {
        var countBefore = _displayedCount;
        await source.LoadMoreAsync(batchSize).ConfigureAwait(false);
        ViewAsync.Post(() =>
        {
            if (IsRetired || refreshGeneration != _refreshGeneration)
                return;

            if (_displayedCount > countBefore)
                _consecutiveEmptyAutoLoads = 0;
            else if (string.IsNullOrWhiteSpace(source.State.PaginationError))
                _consecutiveEmptyAutoLoads++;

            ScheduleCheckLoadMore();
        });
    }

    internal static bool ShouldLoadMore(
        double value,
        double pageSize,
        double upper,
        int displayedCount,
        int targetBatchSize)
    {
        if (displayedCount <= 0 || pageSize <= 0 || upper <= 0)
            return false;

        if (displayedCount < targetBatchSize)
            return true;

        // Start fetching the next page roughly a full viewport ahead of the bottom so scrolling stays seamless
        // and large/fullscreen windows keep loading until the viewport plus buffer is filled.
        var prefetchDistance = Math.Max(900.0, pageSize * 1.25);
        return value + pageSize >= upper - prefetchDistance;
    }

    private void OnStateChanged(object? sender, VideoListPresentationState state)
    {
        ViewAsync.Post(() =>
        {
            RefreshLoadingChanged?.Invoke(this, state.IsLoading || state.IsLoadingMore);
            Render(state);
        });
    }

    private void Render(VideoListPresentationState state)
    {
        if (_videoModel is null)
            return;

        var videos = state.Videos;
        var previousCount = _displayedCount;
        var nextFirstId = videos.Count > 0 ? videos[0].Id : null;
        var isNewFeed = videos.Count > 0 &&
                        previousCount > 0 &&
                        !string.Equals(_firstDisplayedId, nextFirstId, StringComparison.Ordinal);

        if (thumbnails is not null && videos.Count > 0 && (previousCount == 0 || isNewFeed))
        {
            var prefetchCount = Math.Min(videos.Count, ThumbnailPrefetchCount);
            var urls = new List<string>(prefetchCount);
            for (var i = 0; i < prefetchCount; i++)
                if (!videos[i].IsShort && !string.IsNullOrWhiteSpace(videos[i].ThumbnailUrl))
                    urls.Add(videos[i].ThumbnailUrl);
            if (urls.Count > 0)
                thumbnails.Prefetch(urls);
        }

        _videoModel.SetItems(videos);
        _displayedCount = videos.Count;
        _firstDisplayedId = nextFirstId;

        if (isNewFeed || videos.Count == 0)
            _consecutiveEmptyAutoLoads = 0;

        if (isNewFeed && !_refreshScrollPending)
        {
            var generation = ++_refreshGeneration;
            ScheduleRefreshScroll(generation);
            ScrollToTop();
        }

        UpdatePaginationErrorFooter(state);

        if (state.IsLoading && _displayedCount == 0)
        {
            VideoListStack.VisibleChildName = "loading";
            return;
        }

        if (_displayedCount > 0)
        {
            VideoListPaginationLoadingRevealer.RevealChild = state.IsLoadingMore;
            VideoListPaginationLoadingLabel.SetText(state.PaginationLoadingMessage);
            VideoListStack.VisibleChildName = "content";
            if (state is { IsLoading: false, IsLoadingMore: false } && source.HasMore &&
                string.IsNullOrWhiteSpace(state.PaginationError))
                ScheduleCheckLoadMore();
            return;
        }

        VideoListStatusPage.Title = state.Status.Title;
        VideoListStatusPage.Description = state.Status.Description;
        VideoListStatusPage.IconName = state.Status.IconName;
        _currentStatusAction = state.Status.Action;
        VideoListRetryButton.Label = state.Status.ActionLabel ?? "Retry";
        VideoListRetryButton.Visible = state.Status.ShowRetry || state.Status.Action is not null ||
                                       !string.IsNullOrWhiteSpace(state.Status.ActionLabel);
        VideoListStack.VisibleChildName = "status";
    }

    private void UpdatePaginationErrorFooter(VideoListPresentationState state)
    {
        var show = !string.IsNullOrWhiteSpace(state.PaginationError)
                   && !state.IsLoadingMore
                   && _displayedCount > 0;
        if (show)
            VideoListPaginationErrorLabel.SetText(state.PaginationError!);
        VideoListPaginationErrorRevealer.RevealChild = show;
    }
}