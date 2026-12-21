using Adw;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Browsing.Channel;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Browsing.Components;

/// <summary>
///     Reusable, lazily-created Libadwaita <see cref="Popover" /> displaying a <c>.boxed-list</c>
///     of collaborator channels for multichannel uploads. Avatars are fetched on demand only when
///     the popover is opened and released when dismissed.
/// </summary>
public sealed class ChannelPickerPopover(
    ViewContext context,
    IThumbnailService? thumbnails,
    Action<VideoChannel> onChannelSelected,
    PositionType position = PositionType.Bottom) : IDisposable
{
    private const int AvatarPixelSize = 32;
    private const int AvatarDecodeSize = 64;
    private static readonly ILogger Logger = Log.ForContext<ChannelPickerPopover>();

    private readonly List<(ActionRow Row, SignalHandler<ActionRow> Handler)> _rowHandlers = [];
    private readonly List<Texture> _ownedTextures = [];

    private CancellationTokenSource? _loadCts;
    private bool _disposed;
    private bool _isOpen;
    private ListBox? _listBox;
    private Widget? _parentWidget;
    private Popover? _popover;
    private SignalHandler<Popover>? _closedHandler;
    private ScrolledWindow? _scroller;
    private Box? _loadingBox;

    public event Action<bool>? OpenChanged;

    public bool IsOpen => _isOpen;

    public void Show(
        Widget parentWidget,
        IReadOnlyList<VideoChannel> channels,
        Func<CancellationToken, Task<IReadOnlyList<VideoChannel>>>? resolveFallbackAsync = null)
    {
        if (_disposed)
            return;

        if (_popover is not null && !ReferenceEquals(_parentWidget, parentWidget))
            DestroyPopover();

        EnsurePopover(parentWidget);
        if (_popover is null || _listBox is null || _scroller is null || _loadingBox is null)
            return;

        CancelAndClearRows();

        var navigable = FilterNavigable(channels);
        if (navigable.Count > 0)
        {
            _loadingBox.Visible = false;
            _scroller.Visible = true;
            PopulateRows(navigable);
            OpenPopover();
            return;
        }

        if (resolveFallbackAsync is null)
            return;

        _scroller.Visible = false;
        _loadingBox.Visible = true;
        OpenPopover();

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        ResolveChannelsAsync(resolveFallbackAsync, cts.Token).FireAndForget(Logger);
    }

    public void Dismiss()
    {
        if (_popover is not null && _isOpen)
            _popover.Popdown();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelAndClearRows();
        DestroyPopover();
        OpenChanged = null;
    }

    private void EnsurePopover(Widget parentWidget)
    {
        if (_popover is not null)
            return;

        _parentWidget = parentWidget;
        _popover = Popover.New();
        _popover.HasArrow = true;
        _popover.Position = position;
        _popover.Autohide = true;
        _popover.AddCssClass("channel-picker-popover");
        _popover.SetParent(parentWidget);

        var root = Box.New(Orientation.Vertical, 2);
        root.WidthRequest = 236;

        var heading = Label.New("Channels");
        heading.Xalign = 0;
        heading.MarginTop = 4;
        heading.MarginBottom = 2;
        heading.MarginStart = 10;
        heading.MarginEnd = 10;
        heading.AddCssClass("caption-heading");
        heading.AddCssClass("dim-label");
        root.Append(heading);

        _loadingBox = Box.New(Orientation.Horizontal, 8);
        _loadingBox.Halign = Align.Center;
        _loadingBox.MarginTop = 14;
        _loadingBox.MarginBottom = 14;
        _loadingBox.Visible = false;

        var spinner = Adw.Spinner.New();
        spinner.WidthRequest = 20;
        spinner.HeightRequest = 20;
        _loadingBox.Append(spinner);

        root.Append(_loadingBox);

        _listBox = ListBox.New();
        _listBox.SelectionMode = SelectionMode.None;
        _listBox.AddCssClass("channel-picker-list");

        _scroller = ScrolledWindow.New();
        _scroller.HscrollbarPolicy = PolicyType.Never;
        _scroller.VscrollbarPolicy = PolicyType.Automatic;
        _scroller.MaxContentHeight = 280;
        _scroller.PropagateNaturalHeight = true;
        _scroller.Child = _listBox;

        root.Append(_scroller);
        _popover.Child = root;

        _closedHandler = OnPopoverClosed;
        _popover.OnClosed += _closedHandler;
    }

    private void OpenPopover()
    {
        if (_popover is null || _disposed)
            return;

        if (!_isOpen)
        {
            _isOpen = true;
            OpenChanged?.Invoke(true);
        }

        _popover.Popup();
    }

    private void OnPopoverClosed(Popover sender, EventArgs args)
    {
        var wasOpen = _isOpen;
        _isOpen = false;
        CancelAndClearRows();
        if (wasOpen)
            OpenChanged?.Invoke(false);
    }

    private async Task ResolveChannelsAsync(
        Func<CancellationToken, Task<IReadOnlyList<VideoChannel>>> resolveFallbackAsync,
        CancellationToken ct)
    {
        try
        {
            var resolved = await resolveFallbackAsync(ct).ConfigureAwait(false);
            var navigable = FilterNavigable(resolved);

            context.Async.Post(() =>
            {
                if (_disposed || ct.IsCancellationRequested || !_isOpen ||
                    _loadingBox is null || _scroller is null)
                    return;

                _loadingBox.Visible = false;
                if (navigable.Count == 0)
                {
                    Dismiss();
                    return;
                }

                if (navigable.Count == 1)
                {
                    var only = navigable[0];
                    Dismiss();
                    onChannelSelected(only);
                    return;
                }

                _scroller.Visible = true;
                PopulateRows(navigable);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to resolve collaborator channels for picker popover");
            context.Async.Post(Dismiss);
        }
    }

    private void PopulateRows(IReadOnlyList<VideoChannel> channels)
    {
        if (_listBox is null)
            return;

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        foreach (var channel in channels)
        {
            var row = ActionRow.New();
            row.UseMarkup = false;
            row.Activatable = true;
            row.Title = channel.Name;
            row.TitleLines = 1;

            var subtitle = FormatSubtitle(channel);
            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                row.Subtitle = subtitle;
                row.SubtitleLines = 1;
            }

            var avatarStack = Stack.New();
            avatarStack.WidthRequest = AvatarPixelSize;
            avatarStack.HeightRequest = AvatarPixelSize;
            avatarStack.Valign = Align.Center;
            avatarStack.Overflow = Overflow.Hidden;
            avatarStack.TransitionType = StackTransitionType.Crossfade;
            avatarStack.TransitionDuration = 150;
            avatarStack.AddCssClass("media-avatar-stack");

            var loadingBin = Bin.New();
            loadingBin.AddCssClass("media-skeleton");
            loadingBin.AddCssClass("media-skeleton-circle");
            avatarStack.AddNamed(loadingBin, MediaStackState.Loading);

            var avatar = Avatar.New(AvatarPixelSize, null, false);
            avatar.Valign = Align.Center;
            avatarStack.AddNamed(avatar, MediaStackState.Picture);

            var fallbackIcon = Image.NewFromIconName("avatar-default-symbolic");
            fallbackIcon.PixelSize = 18;
            fallbackIcon.Halign = Align.Center;
            fallbackIcon.Valign = Align.Center;
            fallbackIcon.AddCssClass("media-fallback-icon");
            avatarStack.AddNamed(fallbackIcon, MediaStackState.Fallback);

            var hasAvatarUrl = thumbnails is not null && !string.IsNullOrWhiteSpace(channel.AvatarUrl);
            MediaStackState.Reset(avatarStack, hasAvatarUrl);
            row.AddPrefix(avatarStack);

            var chevron = Image.NewFromIconName("go-next-symbolic");
            chevron.PixelSize = 14;
            chevron.Valign = Align.Center;
            chevron.AddCssClass("dim-label");
            row.AddSuffix(chevron);

            var capturedChannel = channel;
            SignalHandler<ActionRow> handler = (_, _) =>
            {
                Dismiss();
                onChannelSelected(capturedChannel);
            };
            row.OnActivated += handler;
            _rowHandlers.Add((row, handler));
            _listBox.Append(row);

            if (hasAvatarUrl)
                LoadAvatarAsync(avatarStack, avatar, channel.AvatarUrl!, cts.Token).FireAndForget(Logger);
        }
    }

    private async Task LoadAvatarAsync(Stack avatarStack, Avatar avatar, string avatarUrl, CancellationToken ct)
    {
        if (thumbnails is null)
            return;

        try
        {
            var thumbnail = await thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (thumbnail is null || ct.IsCancellationRequested)
            {
                context.Async.Post(() =>
                {
                    if (!_disposed && !ct.IsCancellationRequested && _isOpen)
                        avatarStack.VisibleChildName = MediaStackState.Fallback;
                });
                return;
            }

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(
                thumbnail.LocalPath, AvatarDecodeSize, AvatarDecodeSize, ct).ConfigureAwait(false);
            if (pixbuf is null || ct.IsCancellationRequested)
            {
                context.Async.Post(() =>
                {
                    if (!_disposed && !ct.IsCancellationRequested && _isOpen)
                        avatarStack.VisibleChildName = MediaStackState.Fallback;
                });
                return;
            }

            var texture = Texture.NewForPixbuf(pixbuf);
            context.Async.Post(() =>
            {
                if (_disposed || ct.IsCancellationRequested || !_isOpen)
                {
                    texture.Dispose();
                    return;
                }

                _ownedTextures.Add(texture);
                avatar.CustomImage = texture;
                avatarStack.VisibleChildName = MediaStackState.Picture;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to load collaborator avatar");
            context.Async.Post(() =>
            {
                if (!_disposed && !ct.IsCancellationRequested && _isOpen)
                    avatarStack.VisibleChildName = MediaStackState.Fallback;
            });
        }
    }

    private void CancelAndClearRows()
    {
        if (_loadCts is not null)
        {
            try
            {
                _loadCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _loadCts.Dispose();
            _loadCts = null;
        }

        foreach (var (row, handler) in _rowHandlers)
            row.OnActivated -= handler;
        _rowHandlers.Clear();

        if (_listBox is not null)
        {
            while (_listBox.GetFirstChild() is { } child)
                _listBox.Remove(child);
        }

        foreach (var texture in _ownedTextures)
            texture.Dispose();
        _ownedTextures.Clear();
    }

    private void DestroyPopover()
    {
        if (_popover is null)
            return;

        if (_closedHandler is not null)
        {
            _popover.OnClosed -= _closedHandler;
            _closedHandler = null;
        }

        if (_isOpen)
        {
            _isOpen = false;
            _popover.Popdown();
        }

        _popover.Unparent();
        _popover = null;
        _parentWidget = null;
        _listBox = null;
        _scroller = null;
        _loadingBox = null;
    }

    internal static string? FormatSubtitle(VideoChannel channel)
    {
        var handle = string.IsNullOrWhiteSpace(channel.Handle)
            ? ChannelFormatter.ExtractHandle(channel.Url)
            : channel.Handle.Trim();
        var subs = channel.SubscriberCount is > 0
            ? ChannelFormatter.FormatSubscribers(channel.SubscriberCount.Value)
            : null;

        if (!string.IsNullOrWhiteSpace(handle) && !string.IsNullOrWhiteSpace(subs))
            return $"{handle} · {subs}";

        return !string.IsNullOrWhiteSpace(handle) ? handle : subs;
    }

    private static List<VideoChannel> FilterNavigable(IReadOnlyList<VideoChannel> channels)
    {
        var result = new List<VideoChannel>(channels.Count);
        foreach (var ch in channels)
        {
            if (ch.IsNavigable)
                result.Add(ch);
        }

        return result;
    }
}
