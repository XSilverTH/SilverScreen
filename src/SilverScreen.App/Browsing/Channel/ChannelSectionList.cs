using Adw;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using Spinner = Adw.Spinner;

namespace SilverScreen.Browsing.Channel;

internal sealed class ChannelSectionList<T> : IChannelSectionView, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<ChannelSectionList<T>>();
    private readonly AsyncScope _async;
    private readonly Copy _copy;
    private readonly Func<T, CancellationToken, ListBoxRow> _createRow;
    private readonly Func<string, string?, CancellationToken, Task<ChannelTabPage<T>>> _fetch;
    private readonly Label _inlineError = Label.New(null);
    private readonly List<T> _items = [];
    private readonly Func<T, string>? _key;
    private readonly HashSet<string>? _keys;
    private readonly Button _more = Button.NewWithLabel("Load More");
    private readonly Button _retry = Button.NewWithLabel("Retry");
    private readonly ListBox _rows = ListBox.New();
    private readonly Stack _stack = Stack.New();
    private readonly StatusPage _status = StatusPage.New();
    private string? _channel;
    private bool _disposed;
    private bool _failed;
    private bool _loaded;
    private string? _next;
    private CancellationTokenSource? _request;
    private double _restoreScroll;
    private bool _retryAppend;
    private CancellationTokenSource? _rowLifetime;

    public ChannelSectionList(AsyncScope ui, Copy copy,
        Func<string, string?, CancellationToken, Task<ChannelTabPage<T>>> fetch,
        Func<T, CancellationToken, ListBoxRow> createRow, Func<T, string>? key = null)
    {
        _async = ui;
        _copy = copy;
        _fetch = fetch;
        _createRow = createRow;
        _key = key;
        _keys = key is null ? null : new HashSet<string>(StringComparer.Ordinal);

        _rows.SelectionMode = SelectionMode.None;
        _rows.AddCssClass("boxed-list");
        var content = Box.New(Orientation.Vertical, 12);
        content.MarginStart = content.MarginEnd = 24;
        content.MarginTop = 12;
        content.MarginBottom = 24;
        content.Append(_rows);
        _inlineError.Halign = Align.Center;
        _inlineError.Wrap = true;
        _inlineError.AddCssClass("dim-label");
        content.Append(_inlineError);
        _more.Halign = Align.Center;
        _more.OnClicked += (_, _) => LoadAsync(!_failed || _retryAppend).FireAndForget(Logger);
        content.Append(_more);

        var clamp = Clamp.New();
        clamp.MaximumSize = 760;
        clamp.TighteningThreshold = 600;
        clamp.Valign = Align.Start;
        clamp.Child = content;
        ScrolledWindow.HscrollbarPolicy = PolicyType.Never;
        ScrolledWindow.Child = clamp;
        if (ScrolledWindow.Vadjustment is { } adjustment)
        {
            adjustment.OnChanged += ApplyRestoredScroll;
            ui.Lifetime.OnRetire(() => adjustment.OnChanged -= ApplyRestoredScroll);
        }

        var spinner = Spinner.New();
        spinner.WidthRequest = spinner.HeightRequest = 32;
        spinner.Halign = spinner.Valign = Align.Center;
        _retry.Halign = Align.Center;
        _retry.AddCssClass("suggested-action");
        _retry.OnClicked += (_, _) => LoadAsync(_retryAppend).FireAndForget(Logger);
        _status.Child = _retry;
        _stack.AddNamed(spinner, "loading");
        _stack.AddNamed(ScrolledWindow, "content");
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
        ClearRows();
        RefreshLoadingChanged = null;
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
                        ClearRows();
                    Append(page.Items);
                    _next = page.ContinuationToken == next ? null : page.ContinuationToken;
                    _loaded = true;
                }

                Render();
                RefreshLoadingChanged?.Invoke(this, false);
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
        var ct = (_rowLifetime ??= new CancellationTokenSource()).Token;
        foreach (var item in items)
        {
            if (_key is not null && !_keys!.Add(_key(item)))
                continue;
            _rows.Append(_createRow(item, ct));
            _items.Add(item);
        }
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
        _rows.Visible = _items.Count != 0;
        _inlineError.Visible = _failed;
        _inlineError.SetText(_failed ? _copy.ErrorTitle : string.Empty);
        _more.Visible = _next is not null || _failed || IsLoading;
        _more.Sensitive = !IsLoading;
        _more.Label = IsLoading ? "Loading…" : _failed ? "Retry" : "Load More";
    }

    private void Reset(string channel)
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        _channel = channel;
        _loaded = _failed = false;
        _next = null;
        ClearRows();
        if (request is not null)
            RefreshLoadingChanged?.Invoke(this, false);
    }

    private void ClearRows()
    {
        _rowLifetime?.Cancel();
        _rowLifetime?.Dispose();
        _rowLifetime = null;
        while (_rows.GetFirstChild() is { } row)
            _rows.Remove(row);
        _items.Clear();
        _keys?.Clear();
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

    internal sealed record Copy(string EmptyTitle, string EmptyDescription, string ErrorTitle, string IconName);

    private sealed record Snapshot(string Channel, T[] Items, string? Next, double Scroll);
}