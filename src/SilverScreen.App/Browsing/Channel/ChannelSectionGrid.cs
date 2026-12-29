using Adw;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using Spinner = Adw.Spinner;

namespace SilverScreen.Browsing.Channel;

internal sealed class ChannelSectionGrid<T> : IChannelSectionView, IDisposable
    where T : class
{
    private static readonly ILogger Logger = Log.ForContext<ChannelSectionGrid<T>>();
    private readonly AsyncScope _async;
    private readonly Copy _copy;
    private readonly Label _errorLabel = Label.New(null);
    private readonly Revealer _errorRevealer = Revealer.New();
    private readonly Func<string, string?, CancellationToken, Task<ChannelTabPage<T>>> _fetch;
    private readonly GridView _grid = GridView.New(null, null);
    private readonly List<T> _items = [];
    private readonly Func<T, string> _key;
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private readonly Revealer _loadingMoreRevealer = Revealer.New();
    private readonly CollectionModel<T, string> _model;
    private readonly Button _retry = Button.NewWithLabel("Retry");
    private readonly Stack _stack = Stack.New();
    private readonly StatusPage _status = StatusPage.New();
    private string? _channel;
    private bool _disposed;
    private bool _failed;
    private bool _loadMoreCheckPending;
    private bool _loaded;
    private string? _next;
    private CancellationTokenSource? _request;
    private double _restoreScroll;
    private bool _retryAppend;

    public ChannelSectionGrid(
        AsyncScope ui,
        Copy copy,
        Func<string, string?, CancellationToken, Task<ChannelTabPage<T>>> fetch,
        Func<T, string> key,
        Action<GridView, CollectionModel<T, string>> bindGrid,
        uint maxColumns = 6)
    {
        var lifetime = ui.Lifetime;
        _async = ui;
        _copy = copy;
        _fetch = fetch;
        _key = key;
        _model = new CollectionModel<T, string>(lifetime, key);

        _grid.MinColumns = 1;
        _grid.MaxColumns = maxColumns;
        _grid.SingleClickActivate = false;
        _grid.MarginStart = 24;
        _grid.MarginEnd = 24;
        _grid.MarginTop = 12;
        _grid.MarginBottom = 12;
        _grid.Hexpand = true;
        _grid.Vexpand = true;
        _grid.AddCssClass("card-grid");
        bindGrid(_grid, _model);

        ScrolledWindow.Hexpand = true;
        ScrolledWindow.Vexpand = true;
        ScrolledWindow.HscrollbarPolicy = PolicyType.Never;
        ScrolledWindow.Child = _grid;

        if (ScrolledWindow.Vadjustment is { } vadj)
        {
            SignalHandler<Adjustment> onScroll = (_, _) => TryLoadMoreIfNeeded();
            SignalHandler<Adjustment> onChanged = (adj, args) =>
            {
                ApplyRestoredScroll(adj, args);
                ScheduleCheckLoadMore();
            };
            vadj.OnValueChanged += onScroll;
            vadj.OnChanged += onChanged;
            lifetime.OnRetire(() =>
            {
                vadj.OnValueChanged -= onScroll;
                vadj.OnChanged -= onChanged;
            });
        }

        SignalHandler<Widget> onMap = (_, _) => ScheduleCheckLoadMore();
        ScrolledWindow.OnMap += onMap;
        lifetime.OnRetire(() => ScrolledWindow.OnMap -= onMap);

        var overlay = Overlay.New();
        overlay.Hexpand = true;
        overlay.Vexpand = true;
        overlay.Child = ScrolledWindow;

        BuildPaginationOverlays(overlay);

        var spinner = Spinner.New();
        spinner.WidthRequest = spinner.HeightRequest = 32;
        spinner.Halign = spinner.Valign = Align.Center;

        _retry.Halign = Align.Center;
        _retry.AddCssClass("suggested-action");
        _retry.AddCssClass("pill");
        _retry.OnClicked += (_, _) => LoadAsync(_retryAppend).FireAndForget(Logger);
        _status.Child = _retry;

        _stack.Hexpand = true;
        _stack.Vexpand = true;
        _stack.AddNamed(spinner, "loading");
        _stack.AddNamed(overlay, "content");
        _stack.AddNamed(_status, "status");
        Render();
    }

    public Widget Widget => _stack;
    public ScrolledWindow ScrolledWindow { get; } = ScrolledWindow.New();
    public bool IsLoading => _request is not null;
    public event EventHandler<bool>? RefreshLoadingChanged;

    public void SetChannel(string channel, string name)
    {
        if (_disposed || string.Equals(_channel, channel, StringComparison.Ordinal))
            return;
        Reset(channel);
        RefreshAsync().FireAndForget(Logger);
    }

    public Task RefreshAsync()
    {
        return LoadAsync(false);
    }

    public object? CaptureState()
    {
        return _loaded && _channel is { } channel
            ? new Snapshot(channel, [.. _items], _next, _restoreScroll > 0
                ? _restoreScroll
                : ScrolledWindow.Vadjustment?.Value ?? 0)
            : null;
    }

    public void RestoreState(object? state)
    {
        if (state is not Snapshot saved)
            return;

        Reset(saved.Channel);
        Append(saved.Items);
        _next = saved.Next;
        _loaded = true;
        _restoreScroll = saved.Scroll;
        Render();
        _async.Idle(() =>
        {
            if (ScrolledWindow.Vadjustment is { } adjustment)
                ApplyRestoredScroll(adjustment, EventArgs.Empty);
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _request?.Cancel();
        _request = null;
        ClearItems();
        RefreshLoadingChanged = null;
    }

    private void BuildPaginationOverlays(Overlay overlay)
    {
        _loadingMoreRevealer.Halign = Align.Center;
        _loadingMoreRevealer.Valign = Align.End;
        _loadingMoreRevealer.RevealChild = false;
        _loadingMoreRevealer.TransitionType = RevealerTransitionType.Crossfade;
        _loadingMoreRevealer.TransitionDuration = 200;
        _loadingMoreRevealer.MarginBottom = 24;

        var loadingPill = Box.New(Orientation.Horizontal, 10);
        loadingPill.Halign = Align.Center;
        loadingPill.CanFocus = false;
        loadingPill.AddCssClass("pagination-loading-pill");

        var pillSpinner = Spinner.New();
        pillSpinner.WidthRequest = pillSpinner.HeightRequest = 16;
        pillSpinner.Valign = Align.Center;
        loadingPill.Append(pillSpinner);

        var loadingLabel = Label.New(_copy.LoadingMoreLabel);
        loadingLabel.AddCssClass("caption");
        loadingLabel.AddCssClass("dimmed");
        loadingPill.Append(loadingLabel);

        _loadingMoreRevealer.Child = loadingPill;
        overlay.AddOverlay(_loadingMoreRevealer);

        _errorRevealer.Halign = Align.Center;
        _errorRevealer.Valign = Align.End;
        _errorRevealer.RevealChild = false;
        _errorRevealer.TransitionType = RevealerTransitionType.Crossfade;
        _errorRevealer.TransitionDuration = 200;
        _errorRevealer.MarginBottom = 24;

        var errorPill = Box.New(Orientation.Horizontal, 10);
        errorPill.Halign = Align.Center;
        errorPill.Valign = Align.Center;
        errorPill.AddCssClass("pagination-loading-pill");

        _errorLabel.Wrap = true;
        _errorLabel.MaxWidthChars = 60;
        _errorLabel.Xalign = 0;
        errorPill.Append(_errorLabel);

        var retryMoreButton = Button.NewWithLabel("Retry");
        retryMoreButton.OnClicked += (_, _) => LoadAsync(true).FireAndForget(Logger);
        errorPill.Append(retryMoreButton);

        _errorRevealer.Child = errorPill;
        overlay.AddOverlay(_errorRevealer);
    }

    private async Task LoadAsync(bool append)
    {
        var next = append ? _next : null;
        if (_disposed || IsLoading || _channel is not { } channel || (append && next is null))
            return;

        using var request = new CancellationTokenSource();
        var ct = request.Token;
        _request = request;
        _failed = false;
        Render();
        RefreshLoadingChanged?.Invoke(this, true);

        ChannelTabPage<T>? page = null;
        try
        {
            page = await _fetch(channel, next, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load channel tab {Tab}", _copy.ErrorTitle);
        }

        try
        {
            await _async.InvokeAsync(() =>
            {
                _request = null;
                _failed = page is null;
                _retryAppend = append;
                if (page is not null)
                {
                    if (!append)
                        ClearItems();
                    Append(page.Items);
                    _next = page.ContinuationToken == next ? null : page.ContinuationToken;
                    _loaded = true;
                }

                Render();
                RefreshLoadingChanged?.Invoke(this, false);
                if (page is not null && _next is not null)
                    ScheduleCheckLoadMore();
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !_async.Lifetime.IsActive)
        {
        }
    }

    private void Append(IReadOnlyList<T> items)
    {
        if (items.Count == 0)
            return;

        var added = false;
        foreach (var item in items)
        {
            if (!_keys.Add(_key(item)))
                continue;
            _items.Add(item);
            added = true;
        }

        if (added)
            _model.SetItems(_items);
    }

    private void Render()
    {
        if (_items.Count == 0 && (IsLoading || (!_loaded && !_failed)))
        {
            _stack.VisibleChildName = "loading";
            return;
        }

        if (_items.Count == 0 && (_next is null || _failed))
        {
            _status.IconName = _failed ? "network-error-symbolic" : _copy.IconName;
            _status.Title = _failed ? _copy.ErrorTitle : _copy.EmptyTitle;
            _status.Description = _failed ? "Check your connection and try again." : _copy.EmptyDescription;
            _retry.Visible = _failed;
            _stack.VisibleChildName = "status";
            return;
        }

        _stack.VisibleChildName = "content";
        _loadingMoreRevealer.RevealChild = IsLoading && _items.Count > 0;
        var showError = _failed && !IsLoading && _items.Count > 0;
        if (showError)
            _errorLabel.SetText(_copy.ErrorTitle);
        _errorRevealer.RevealChild = showError;
    }

    private void ScheduleCheckLoadMore()
    {
        if (_disposed || _loadMoreCheckPending)
            return;

        _loadMoreCheckPending = true;
        _async.Idle(() =>
        {
            _loadMoreCheckPending = false;
            if (!_disposed)
                TryLoadMoreIfNeeded();
        });
    }

    private void TryLoadMoreIfNeeded()
    {
        if (_disposed || IsLoading || _failed || _items.Count == 0 || _next is null ||
            !ScrolledWindow.GetMapped() || ScrolledWindow.Vadjustment is not { } vadj)
            return;

        if (vadj.PageSize <= 0 || vadj.Upper <= 0)
            return;

        var prefetchDistance = Math.Max(600.0, vadj.PageSize * 1.1);
        if (vadj.Value + vadj.PageSize >= vadj.Upper - prefetchDistance)
            LoadAsync(true).FireAndForget(Logger);
    }

    private void Reset(string channel)
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        _channel = channel;
        _loaded = _failed = false;
        _next = null;
        ClearItems();
        if (request is not null)
            RefreshLoadingChanged?.Invoke(this, false);
    }

    private void ClearItems()
    {
        _items.Clear();
        _keys.Clear();
        _model.SetItems(_items);
        _restoreScroll = 0;
        if (ScrolledWindow.Vadjustment is { } adjustment)
            adjustment.Value = 0;
    }

    private void ApplyRestoredScroll(Adjustment adjustment, EventArgs args)
    {
        var max = adjustment.Upper - adjustment.PageSize;
        if (_restoreScroll <= 0 || adjustment.PageSize <= 0 || max <= 0)
            return;
        var value = Math.Min(_restoreScroll, max);
        _restoreScroll = 0;
        adjustment.Value = value;
    }

    internal sealed record Copy(
        string EmptyTitle,
        string EmptyDescription,
        string ErrorTitle,
        string LoadingMoreLabel,
        string IconName);

    private sealed record Snapshot(string Channel, T[] Items, string? Next, double Scroll);
}