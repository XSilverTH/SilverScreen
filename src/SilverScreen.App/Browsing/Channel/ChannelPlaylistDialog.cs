using Adw;
using Gdk;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using Dialog = Adw.Dialog;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Browsing.Channel;

[View]
public sealed partial class ChannelPlaylistDialog(
    ChannelPlaylist playlist,
    DialogTicket<PlaybackRequest> ticket,
    IChannelPlaylistsService playlists,
    IThumbnailService thumbnails,
    INotificationService? notifications = null) : View<Dialog>
{
    private const int CoverWidth = 288;
    private const int CoverHeight = 162;
    private static readonly ILogger Logger = Log.ForContext<ChannelPlaylistDialog>();
    private readonly List<ChannelPlaylistRowItem> _rows = [];
    private readonly NativeMemoryPressure _coverPressure = new();
    private CollectionModel<ChannelPlaylistRowItem, string> _model = null!;
    private CancellationTokenSource? _request;
    private string? _next;
    private bool _loaded;
    private bool _failed;
    private bool _unavailable;
    private bool _loadingMoreCheckPending;
    private bool _playingAll;

    protected override void OnInitialized()
    {
        Lifetime.OnRetire(_coverPressure.Dispose);
        Lifetime.OnRetire(() =>
        {
            _request?.Cancel();
            _request = null;
        });

        var title = string.IsNullOrWhiteSpace(playlist.Title) ? "Untitled playlist" : playlist.Title;
        var countText = ChannelPlaylistRow.FormatItemCount(playlist.ItemCount);

        Root.Title = title;
        PlaylistHeader.Title = title;
        PlaylistHeader.Subtitle = countText ?? string.Empty;
        HeroTitle.SetText(title);
        if (!string.IsNullOrWhiteSpace(countText))
        {
            HeroSubtitle.SetText(countText);
            HeroSubtitle.Visible = true;
        }

        LoadCoverArtwork();

        _model = new CollectionModel<ChannelPlaylistRowItem, string>(Lifetime, static r => r.Key);
        ViewBindings.BindItems(PlaylistListView)
            .ItemsSource(_model)
            .Selection(ItemSelectionMode.None)
            .PreserveScroll()
            .Template<ChannelPlaylistItemRowView>()
            .Connect();

        if (PlaylistScrolled.Vadjustment is { } vadj)
        {
            SignalHandler<Adjustment> onScroll = (_, _) => TryLoadMoreIfNeeded();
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
        PlaylistScrolled.OnMap += onMap;
        Lifetime.OnRetire(() => PlaylistScrolled.OnMap -= onMap);

        LoadPageAsync(append: false).FireAndForget(Logger);
    }

    private void LoadCoverArtwork()
    {
        var hasCover = !string.IsNullOrWhiteSpace(playlist.ThumbnailUrl);
        MediaStackState.Reset(CoverStack, hasCover);
        if (!hasCover)
            return;

        var url = playlist.ThumbnailUrl!;
        Bind(CoverPicture, p => p.Paintable)
            .FromAsync(ct => LoadCoverTextureAsync(url, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (IsRetired)
                    return;

                _coverPressure.Track(ImagePixbufLoader.EstimateTextureBytes(CoverPicture.Paintable));
                MediaStackState.Apply(CoverStack, state, CoverPicture.Paintable is not null);
            });
    }

    private async Task<Paintable?> LoadCoverTextureAsync(string url, CancellationToken ct)
    {
        try
        {
            return await ImagePixbufLoader
                .LoadTextureAsync(thumbnails, url, CoverWidth, CoverHeight, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load playlist dialog cover");
            return null;
        }
    }

    private async Task LoadPageAsync(bool append)
    {
        var next = append ? _next : null;
        if (IsRetired || _request is not null || (append && next is null))
            return;

        using var cts = new CancellationTokenSource();
        var ct = cts.Token;
        _request = cts;
        _failed = false;
        Render();

        ChannelTabPage<ChannelPlaylistItem>? page = null;
        var failed = false;
        try
        {
            page = await playlists.GetItemsPageAsync(playlist.Id, next, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load playlist items for {PlaylistId}", playlist.Id);
            failed = true;
        }

        try
        {
            await ViewAsync.InvokeAsync(() =>
            {
                _request = null;
                if (!failed && page is null && !append)
                {
                    _unavailable = true;
                    Render();
                    return;
                }

                _failed = failed || page is null;
                if (page is not null)
                {
                    if (!append)
                        _rows.Clear();

                    foreach (var item in page.Items)
                    {
                        var index = _rows.Count + 1;
                        var key = item.Video is { } video
                            ? $"{index}:{video.Id}"
                            : $"{index}:unavailable";
                        _rows.Add(new ChannelPlaylistRowItem(key, index, item, PlaySingleVideo));
                    }

                    _model.SetItems(_rows);
                    _next = page.ContinuationToken == next ? null : page.ContinuationToken;
                    _loaded = true;
                }

                Render();
                if (page is not null && _next is not null)
                    ScheduleCheckLoadMore();
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !ViewAsync.Lifetime.IsActive)
        {
        }
    }

    private void Render()
    {
        if (_unavailable)
        {
            PlaylistStack.VisibleChildName = "unavailable";
            return;
        }

        if (_rows.Count == 0 && (_request is not null || (!_loaded && !_failed)))
        {
            PlaylistStack.VisibleChildName = "loading";
            return;
        }

        if (_rows.Count == 0)
        {
            StatusPage.IconName = _failed ? "network-error-symbolic" : "video-x-generic-symbolic";
            StatusPage.Title = _failed ? "Could not load playlist videos" : "No videos to show";
            StatusPage.Description = _failed
                ? "Check your connection and try again."
                : "YouTube didn’t return any videos for this playlist.";
            RetryButton.Visible = _failed;
            PlaylistStack.VisibleChildName = "status";
            return;
        }

        PlaylistStack.VisibleChildName = "content";
        LoadingMoreRevealer.RevealChild = _request is not null;
        ErrorMoreRevealer.RevealChild = _failed && _request is null;

        var hasPlayable = _rows.Any(static r => r.Item.Video is not null);
        PlayAllButton.Sensitive = !_playingAll && (hasPlayable || _next is not null);
    }

    private void PlaySingleVideo(VideoSummary video)
    {
        ticket.Complete(new PlaybackRequest([video]));
    }

    private void OnPlayAllClicked()
    {
        if (_playingAll)
            return;

        ViewAsync.Run(PlayAllAsync);
    }

    private async Task PlayAllAsync(CancellationToken ct)
    {
        _playingAll = true;
        PlayAllButton.Sensitive = false;
        PlayAllIcon.Visible = false;
        PlayAllSpinner.Visible = true;
        PlayAllLabel.SetText("Loading…");

        try
        {
            var videos = new List<VideoSummary>(_rows.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in _rows)
            {
                if (row.Item.Video is { } video && seen.Add(video.Id))
                    videos.Add(video);
            }

            var token = _next;
            while (!string.IsNullOrEmpty(token))
            {
                var page = await playlists.GetItemsPageAsync(playlist.Id, token, ct).ConfigureAwait(false);
                if (page is null)
                    break;

                foreach (var item in page.Items)
                {
                    if (item.Video is { } video && seen.Add(video.Id))
                        videos.Add(video);
                }

                if (string.IsNullOrEmpty(page.ContinuationToken) || page.ContinuationToken == token)
                    break;
                token = page.ContinuationToken;
            }

            await ViewAsync.InvokeAsync(() =>
            {
                if (videos.Count == 0)
                {
                    notifications?.ShowToast("No playable videos found in this playlist.");
                    return;
                }

                ticket.Complete(new PlaybackRequest([.. videos]));
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load remaining playlist items for Play All");
            await ViewAsync.InvokeAsync(() =>
                notifications?.ShowToast("Could not load all playlist videos."), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            if (!IsRetired)
            {
                await ViewAsync.InvokeAsync(() =>
                {
                    _playingAll = false;
                    PlayAllSpinner.Visible = false;
                    PlayAllIcon.Visible = true;
                    PlayAllLabel.SetText("Play All");
                    Render();
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private void OnRetryClicked() => LoadPageAsync(append: false).FireAndForget(Logger);
    private void OnRetryMoreClicked() => LoadPageAsync(append: true).FireAndForget(Logger);

    private void ScheduleCheckLoadMore()
    {
        if (IsRetired || _loadingMoreCheckPending)
            return;

        _loadingMoreCheckPending = true;
        ViewAsync.Idle(() =>
        {
            _loadingMoreCheckPending = false;
            if (!IsRetired)
                TryLoadMoreIfNeeded();
        });
    }

    private void TryLoadMoreIfNeeded()
    {
        if (IsRetired || _request is not null || _failed || _rows.Count == 0 || _next is null ||
            !PlaylistScrolled.GetMapped() || PlaylistScrolled.Vadjustment is not { } vadj)
            return;

        if (vadj.PageSize <= 0 || vadj.Upper <= 0)
            return;

        var prefetchDistance = Math.Max(450.0, vadj.PageSize * 1.1);
        if (vadj.Value + vadj.PageSize >= vadj.Upper - prefetchDistance)
            LoadPageAsync(append: true).FireAndForget(Logger);
    }
}
