using Gdk;
using Gio;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;
using SilverScreen.Downloads;
using Menu = Gio.Menu;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Browsing.Components;

/// <summary>
///     Context and overflow menu for <see cref="VideoCardView" /> built on Giral's
///     <see cref="ActionScope" />, <see cref="NativeMenu" />, and <see cref="TextClipboard" />.
/// </summary>
public sealed class VideoCardContextMenu : IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<VideoCardContextMenu>();
    private readonly TextClipboard _clipboard;
    private readonly ViewContext _context;
    private readonly IDownloadService? _downloads;
    private readonly Menu _menuModel = Menu.New();
    private readonly INavigationService _navigation;
    private readonly INotificationService _notifications;
    private readonly IPlaybackService _playback;
    private readonly IPreferencesService? _preferences;
    private readonly IQueueService _queue;

    private ActionScope? _actions;
    private bool _disposed;
    private LifetimeScope? _dynamicChannelLifetime;
    private LifetimeScope? _dynamicDownloadLifetime;
    private bool _hasMultiChannelMenu;
    private bool _hasUpcomingMenu;
    private MenuButton? _menuButton;
    private Widget? _parentWidget;
    private PopoverMenu? _popoverMenu;
    private VideoSummary? _video;

    public VideoCardContextMenu(
        ViewContext context,
        INavigationService navigation,
        IPlaybackService playback,
        IQueueService queue,
        INotificationService notifications,
        TextClipboard clipboard,
        IDownloadService? downloads = null,
        IPreferencesService? preferences = null)
    {
        _context = context;
        _navigation = navigation;
        _playback = playback;
        _queue = queue;
        _notifications = notifications;
        _clipboard = clipboard;
        _downloads = downloads;
        _preferences = preferences;

        if (_preferences is not null)
            _preferences.PreferencesChanged += OnPreferencesChanged;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_preferences is not null)
            _preferences.PreferencesChanged -= OnPreferencesChanged;

        _dynamicChannelLifetime?.Retire();
        _dynamicChannelLifetime = null;

        _dynamicDownloadLifetime?.Retire();
        _dynamicDownloadLifetime = null;

        if (_popoverMenu is not null)
        {
            _popoverMenu.Popdown();
            _popoverMenu.Unparent();
            _popoverMenu.InsertActionGroup("video", null);
            _popoverMenu = null;
        }

        _menuButton?.InsertActionGroup("video", null);
        _menuButton = null;
        _parentWidget = null;
        _actions = null;
    }

    public void AttachTo(Widget parentWidget, MenuButton menuButton)
    {
        _parentWidget = parentWidget;
        _menuButton = menuButton;

        _actions = ActionScope.ForWidget(parentWidget, "video", _context.Lifetime, _context.Dispatcher);
        _actions.Add("play", () =>
        {
            if (_video is { } v) Play(v);
        });
        _actions.Add("play-alternate", () =>
        {
            if (_video is { } v) PlayAlternate(v);
        });
        _actions.Add("add-to-queue", () =>
        {
            if (_video is { } v) AddToQueue(v);
        });
        _actions.Add("open-channel", () =>
        {
            if (_video is { } v) OpenChannel(v);
        });
        _actions.Add("copy-link", () =>
        {
            if (_video is { } v) CopyLink(v);
        });

        menuButton.InsertActionGroup("video", (ActionGroup)_actions.Group);
        menuButton.MenuModel = _menuModel;
        RebuildMenuModel();
    }

    public void SetVideo(VideoSummary? video)
    {
        var previous = _video;
        _video = video;

        if (video is null)
            return;

        var isMulti = video.IsMultiChannel;
        if (_actions is not null && !_disposed && _context.Lifetime.IsActive &&
            (isMulti || _hasMultiChannelMenu || _hasUpcomingMenu != IsUpcoming(video) ||
             (previous is { IsMultiChannel: true } && !previous.Channels.Equals(video.Channels))))
            RebuildMenuModel();
    }

    public void Dismiss()
    {
        _popoverMenu?.Popdown();
    }

    public void ShowAt(int x = -1, int y = -1)
    {
        if (_video is null || _parentWidget is null || _disposed)
            return;

        EnsurePopover();
        if (_popoverMenu is null)
            return;

        _popoverMenu.SetPointingTo(new Rectangle
        {
            X = x >= 0 ? x : Math.Max(0, _parentWidget.GetWidth() / 2),
            Y = y >= 0 ? y : Math.Max(0, _parentWidget.GetHeight() / 2),
            Width = 1,
            Height = 1
        });
        _popoverMenu.Popup();
    }

    public void Play(VideoSummary video)
    {
        if (IsUpcoming(video))
        {
            if (GetWatchUrl(video) is { } url)
                UiHelpers.OpenExternalUrlAsync(_parentWidget, url, _notifications).FireAndForget(Logger);
            return;
        }

        PlayInternalAsync(video, false).FireAndForget(Logger);
    }

    public void AddToQueue(VideoSummary video)
    {
        if (IsUpcoming(video))
        {
            _notifications.ShowToast("This stream is not available to play yet.");
            return;
        }

        _queue.Add(video);
        _notifications.ShowToast($"Added “{video.Title}” to queue");
    }

    public void OpenChannel(VideoSummary video)
    {
        if (VideoChannel.IsNavigableUrl(video.ChannelUrl))
            _navigation.NavigateToChannel(video.ChannelUrl!, video.ChannelName);
        else if (video.Channels.Count > 0 && video.Channels[0].IsNavigable)
            _navigation.NavigateToChannel(video.Channels[0].Url, video.Channels[0].Name);
    }

    private void EnsurePopover()
    {
        if (_popoverMenu is not null || _parentWidget is null || _actions is null)
            return;

        _popoverMenu = PopoverMenu.NewFromModel(_menuModel);
        _popoverMenu.HasArrow = false;
        _popoverMenu.SetParent(_parentWidget);
        _popoverMenu.InsertActionGroup("video", (ActionGroup)_actions.Group);
    }

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        _context.Async.Post(() =>
        {
            if (!_disposed && _parentWidget is not null)
                RebuildMenuModel();
        });
    }

    private void RebuildMenuModel()
    {
        if (_actions is null || _disposed || !_context.Lifetime.IsActive)
            return;

        _dynamicChannelLifetime?.Retire();
        _dynamicChannelLifetime = _context.Lifetime.CreateChild();
        var chLifetime = _dynamicChannelLifetime;

        _dynamicDownloadLifetime?.Retire();
        _dynamicDownloadLifetime = _context.Lifetime.CreateChild();
        var dlLifetime = _dynamicDownloadLifetime;

        var multiChannels = _video is { IsMultiChannel: true } multiVideo ? multiVideo.Channels : default;
        _hasMultiChannelMenu = multiChannels.Count > 1;
        _hasUpcomingMenu = _video is { } video && IsUpcoming(video);

        NativeMenu.Rebuild(_menuModel, menu =>
        {
            if (_hasUpcomingMenu)
                menu.Item("Open on YouTube", "video.play");
            else
                menu.Item("Play", "video.play")
                    .Item("Open in other player", "video.play-alternate")
                    .Item("Add to queue", "video.add-to-queue");

            if (!_hasUpcomingMenu && _downloads is not null && _preferences is not null)
            {
                var prefs = _preferences.GetPreferences();
                var behavior = DownloadActionHelper.GetBehavior(prefs);
                if (behavior == DownloadTriggerBehavior.ShowPresetMenu)
                {
                    menu.Submenu("Download", sub =>
                        DownloadActionHelper.PopulateMenuSection(
                            sub,
                            _actions,
                            dlLifetime,
                            prefs,
                            () => _video is { } v ? [v] : [],
                            _parentWidget ?? _menuButton!,
                            _context,
                            _downloads,
                            _notifications));
                }
                else
                {
                    _actions.Add("download-direct", () =>
                    {
                        if (_video is not { } v) return;
                        if (behavior == DownloadTriggerBehavior.ImmediatePreset &&
                            _preferences.GetPreferences().DownloadPresets is { Length: > 0 } presets)
                            DownloadActionHelper.EnqueueAsync([v], presets[0].Options, presets[0].Name, _downloads,
                                _notifications).FireAndForget(Logger);
                        else if ((_parentWidget ?? _menuButton) is { } anchor)
                            DownloadActionHelper.PresentOptionsDialog(anchor, _context, [v], _downloads,
                                _notifications);
                    }, routeLifetime: dlLifetime);
                    menu.Item("Download", "video.download-direct");
                }
            }

            if (_hasMultiChannelMenu)
                menu.Submenu("Open channel", sub =>
                {
                    for (var i = 0; i < multiChannels.Count; i++)
                    {
                        var channel = multiChannels[i];
                        if (!channel.IsNavigable)
                            continue;
                        var actionName = $"open-channel-{i}";
                        _actions.Add(actionName, () => _navigation.NavigateToChannel(channel.Url, channel.Name),
                            routeLifetime: chLifetime);
                        sub.Item(channel.Name, $"video.{actionName}");
                    }
                });
            else
                menu.Item("Open channel", "video.open-channel");

            menu.Item("Copy link", "video.copy-link");
        });
    }

    private void PlayAlternate(VideoSummary video)
    {
        PlayInternalAsync(video, true).FireAndForget(Logger);
    }

    private static bool IsUpcoming(VideoSummary video)
    {
        return video.BroadcastState == VideoBroadcastState.Upcoming;
    }

    private static string? GetWatchUrl(VideoSummary video)
    {
        return string.IsNullOrWhiteSpace(video.WatchUrl) ? PlaybackRequest.BuildWatchUrl(video.Id) : video.WatchUrl;
    }

    private void CopyLink(VideoSummary video)
    {
        var link = GetWatchUrl(video);
        if (!string.IsNullOrWhiteSpace(link))
            _clipboard.SetText(link);
    }

    private async Task PlayInternalAsync(VideoSummary video, bool alternate)
    {
        try
        {
            var task = alternate
                ? _playback.PlayAlternateAsync(new PlaybackRequest([video]))
                : _playback.PlayAsync(new PlaybackRequest([video]));
            var result = await task.ConfigureAwait(false);
            if (!PlaybackResult.IsSuccessStatus(result))
                _notifications.ShowToast(result);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to start playback for video");
            _notifications.ShowToast($"Could not start playback for “{video.Title}”.");
        }
    }
}