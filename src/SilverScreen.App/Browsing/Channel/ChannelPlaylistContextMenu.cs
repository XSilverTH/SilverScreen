using System.Runtime.InteropServices;
using Gdk;
using Gio;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;
using SilverScreen.Downloads;
using Menu = Gio.Menu;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Browsing.Channel;

internal static class ChannelPlaylistActions
{
    private static string BuildPlaylistUrl(string playlistId)
    {
        return $"https://www.youtube.com/playlist?list={Uri.EscapeDataString(playlistId)}";
    }

    public static async Task<List<VideoSummary>> FetchAllPlayableVideosAsync(
        IChannelService playlists,
        string playlistId,
        CancellationToken ct,
        IEnumerable<VideoSummary>? alreadyLoaded = null,
        string? startToken = null)
    {
        var videos = new List<VideoSummary>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (alreadyLoaded is not null)
            videos.AddRange(alreadyLoaded.Where(video => seen.Add(video.Id)));

        var token = startToken;
        if (alreadyLoaded is not null && string.IsNullOrEmpty(token))
            return videos;

        while (true)
        {
            var page = await playlists.GetPlaylistItemsPageAsync(playlistId, token, ct).ConfigureAwait(false);
            if (page is null)
                break;

            foreach (var item in page.Items)
                if (item.Video is { } video && seen.Add(video.Id))
                    videos.Add(video);

            if (string.IsNullOrEmpty(page.ContinuationToken) || page.ContinuationToken == token)
                break;
            token = page.ContinuationToken;
        }

        return videos;
    }

    public static async Task PlayAllAsync(
        ChannelPlaylist playlist,
        bool shuffle,
        IChannelService playlists,
        IPlaybackModeRoutingService playback,
        INotificationService? notifications,
        CancellationToken ct)
    {
        var videos = await FetchAllPlayableVideosAsync(playlists, playlist.Id, ct).ConfigureAwait(false);
        if (videos.Count == 0)
        {
            notifications?.ShowToast("No playable videos found in this playlist.");
            return;
        }

        if (shuffle && videos.Count > 1)
            Random.Shared.Shuffle(CollectionsMarshal.AsSpan(videos));

        await UiHelpers.PlayAndToastAsync(
                playback,
                new PlaybackRequest([.. videos]),
                notifications,
                "channel playlist",
                fallbackTitle: playlist.Title)
            .ConfigureAwait(false);
    }

    public static async Task AddAllToQueueAsync(
        ChannelPlaylist playlist,
        IChannelService playlists,
        IQueueService queue,
        INotificationService? notifications,
        CancellationToken ct)
    {
        var videos = await FetchAllPlayableVideosAsync(playlists, playlist.Id, ct).ConfigureAwait(false);
        if (videos.Count == 0)
        {
            notifications?.ShowToast("No playable videos found in this playlist.");
            return;
        }

        foreach (var video in videos)
            queue.Add(video);

        var label = videos.Count == 1 ? "1 video" : $"{videos.Count:N0} videos";
        notifications?.ShowToast($"Added {label} to Watch Queue");
    }

    public static void CopyPlaylistLink(
        ChannelPlaylist playlist,
        TextClipboard clipboard,
        INotificationService? notifications)
    {
        clipboard.SetText(BuildPlaylistUrl(playlist.Id));
        notifications?.ShowToast("Copied playlist link");
    }
}

/// <summary>
///     Right-click context menu for <see cref="ChannelPlaylistCardView" /> exposing Play All,
///     Shuffle, Add All to Watch Queue, native YoutubeAPI playlist download, and Copy Link.
/// </summary>
internal sealed class ChannelPlaylistContextMenu(
    ViewContext context,
    IChannelService playlists,
    IPlaybackModeRoutingService playback,
    IQueueService queue,
    TextClipboard clipboard,
    IDownloadService? downloads = null,
    IPreferencesService? preferences = null,
    INotificationService? notifications = null) : IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<ChannelPlaylistContextMenu>();
    private readonly Menu _menuModel = Menu.New();
    private ActionScope? _actions;
    private bool _disposed;
    private LifetimeScope? _dynamicDownloadLifetime;
    private Widget? _parentWidget;
    private ChannelPlaylist? _playlist;
    private PopoverMenu? _popoverMenu;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (preferences is not null)
            preferences.PreferencesChanged -= OnPreferencesChanged;

        _dynamicDownloadLifetime?.Retire();
        _dynamicDownloadLifetime = null;

        if (_popoverMenu is null)
            return;

        _popoverMenu.Popdown();
        _popoverMenu.Unparent();
        _popoverMenu.InsertActionGroup("playlist", null);
        _popoverMenu = null;
    }

    public void AttachTo(Widget parent)
    {
        _parentWidget = parent;
        _actions = ActionScope.ForWidget(parent, "playlist", context.Lifetime, context.Dispatcher);

        _actions.Add("play-all", () => RunPlaylistAction(false));
        _actions.Add("shuffle", () => RunPlaylistAction(true));
        _actions.Add("queue-all", RunQueueAll);
        _actions.Add("copy-link", RunCopyLink);

        _popoverMenu = PopoverMenu.NewFromModel(_menuModel);
        _popoverMenu.SetParent(parent);
        _popoverMenu.SetHasArrow(false);
        _popoverMenu.SetHalign(Align.Start);
        _popoverMenu.InsertActionGroup("playlist", (ActionGroup)_actions.Group);

        RebuildMenu();

        if (preferences is not null)
            preferences.PreferencesChanged += OnPreferencesChanged;
    }

    public void SetPlaylist(ChannelPlaylist? playlist)
    {
        _playlist = playlist;
    }

    public void ShowAt(int x = -1, int y = -1)
    {
        if (_disposed || _popoverMenu is null || _playlist is null)
            return;

        if (x >= 0 && y >= 0)
            _popoverMenu.SetPointingTo(new Rectangle { X = x, Y = y, Width = 1, Height = 1 });
        else
            _popoverMenu.SetPointingTo(null);

        _popoverMenu.Popup();
    }

    public void Dismiss()
    {
        _popoverMenu?.Popdown();
    }

    private void OnPreferencesChanged(object? sender, AppPreferences _)
    {
        context.Dispatcher.Post(() =>
        {
            if (!_disposed)
                RebuildMenu();
        });
    }

    private void RebuildMenu()
    {
        if (_disposed || _actions is null || _parentWidget is null)
            return;

        _dynamicDownloadLifetime?.Retire();
        _dynamicDownloadLifetime = context.Lifetime.CreateChild();
        _menuModel.RemoveAll();

        var primarySection = Menu.New();
        primarySection.Append("Play All", "playlist.play-all");
        primarySection.Append("Shuffle & Play", "playlist.shuffle");
        primarySection.Append("Add All to Watch Queue", "playlist.queue-all");
        _menuModel.AppendSection(null, primarySection);

        if (downloads is not null && preferences is not null)
        {
            var downloadSection = Menu.New();
            var prefs = preferences.GetPreferences();
            var behavior = DownloadActionHelper.GetBehavior(prefs);

            switch (behavior)
            {
                case DownloadTriggerBehavior.OpenDialog:
                    _actions.Add("download-custom", () =>
                    {
                        if (CreatePlaylistTarget() is { } target)
                            DownloadActionHelper.PresentPlaylistOptionsDialog(
                                _parentWidget, context, target, downloads, notifications);
                    }, routeLifetime: _dynamicDownloadLifetime);
                    downloadSection.Append("Download Playlist…", "playlist.download-custom");
                    break;
                case DownloadTriggerBehavior.ImmediatePreset:
                {
                    var preset = prefs.DownloadPresets[0];
                    _actions.Add("download-preset", () =>
                    {
                        if (CreatePlaylistTarget() is { } target)
                            DownloadActionHelper.EnqueuePlaylistAsync(
                                    target, preset.Options, preset.Name, downloads, notifications)
                                .FireAndForget(Logger);
                    }, routeLifetime: _dynamicDownloadLifetime);
                    downloadSection.Append($"Download Playlist ({preset.Name})", "playlist.download-preset");
                    break;
                }
                default:
                {
                    var subBuilder = NativeMenu.Create();
                    DownloadActionHelper.PopulatePlaylistMenuSection(
                        subBuilder,
                        _actions,
                        _dynamicDownloadLifetime,
                        prefs,
                        CreatePlaylistTarget,
                        _parentWidget,
                        context,
                        downloads,
                        notifications);
                    downloadSection.AppendSubmenu("Download Playlist", subBuilder.Menu);
                    break;
                }
            }

            _menuModel.AppendSection(null, downloadSection);
        }

        var shareSection = Menu.New();
        shareSection.Append("Copy Playlist Link", "playlist.copy-link");
        _menuModel.AppendSection(null, shareSection);
    }

    private DownloadPlaylistTarget? CreatePlaylistTarget()
    {
        return _playlist is { } playlist
            ? new DownloadPlaylistTarget(
                playlist.Id,
                string.IsNullOrWhiteSpace(playlist.Title) ? "Untitled playlist" : playlist.Title,
                playlist.ThumbnailUrl,
                playlist.ItemCount)
            : null;
    }

    private void RunPlaylistAction(bool shuffle)
    {
        if (_playlist is not { } playlist)
            return;

        ChannelPlaylistActions
            .PlayAllAsync(playlist, shuffle, playlists, playback, notifications, CancellationToken.None)
            .FireAndForget(Logger);
    }

    private void RunQueueAll()
    {
        if (_playlist is not { } playlist)
            return;

        ChannelPlaylistActions
            .AddAllToQueueAsync(playlist, playlists, queue, notifications, CancellationToken.None)
            .FireAndForget(Logger);
    }

    private void RunCopyLink()
    {
        if (_playlist is not { } playlist)
            return;

        ChannelPlaylistActions.CopyPlaylistLink(playlist, clipboard, notifications);
    }
}