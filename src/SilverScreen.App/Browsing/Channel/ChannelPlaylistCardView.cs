using Adw;
using Gdk;
using Giral;
using Giral.Adwaita;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;

namespace SilverScreen.Browsing.Channel;

[View]
public sealed partial class ChannelPlaylistCardView(
    IThumbnailService thumbnails,
    IChannelService playlists,
    IPlaybackModeRoutingService playback,
    IQueueService queue,
    IDownloadService? downloads = null,
    IPreferencesService? preferences = null,
    INotificationService? notifications = null) : View<Bin, ChannelPlaylist>
{
    private const int ThumbnailWidth = 320;
    private const int ThumbnailHeight = 180;
    private static readonly ILogger Logger = Log.ForContext<ChannelPlaylistCardView>();
    private readonly NativeMemoryPressure _texturePressure = new();
    private ChannelPlaylistContextMenu? _contextMenu;

    protected override void OnInitialized()
    {
        Lifetime.OnRetire(_texturePressure.Dispose);

        _contextMenu = new ChannelPlaylistContextMenu(
            Context,
            playlists,
            playback,
            queue,
            Clipboard,
            downloads,
            preferences,
            notifications);
        _contextMenu.AttachTo(Card);

        CardInputHelper.Attach(
            Card, Lifetime,
            () =>
            {
                if (TryGetViewModel(out var p)) ViewAsync.Run(ct => OpenPlaylistAsync(p, ct));
            },
            onContextMenu: (x, y) =>
            {
                if (HasViewModel) _contextMenu?.ShowAt(x, y);
            },
            onKeyboardContextMenu: () =>
            {
                if (HasViewModel) _contextMenu?.ShowAt();
            });

        Lifetime.OnRetire(() =>
        {
            _contextMenu.Dispose();
            _contextMenu = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var playlist = ViewModel;
        var title = string.IsNullOrWhiteSpace(playlist.Title) ? "Untitled playlist" : playlist.Title;
        var countText = ChannelFormatter.FormatItemCount(playlist.ItemCount);

        _contextMenu?.Dismiss();
        _contextMenu?.SetPlaylist(playlist);

        TitleLabel.SetText(title);
        Card.TooltipText = countText is null ? title : $"{title} · {countText}";
        ThumbnailPicture.AlternativeText = $"{title} playlist thumbnail";

        if (!string.IsNullOrWhiteSpace(countText))
        {
            CountLabel.SetText(countText);
            CountPill.Visible = true;
        }
        else
        {
            CountLabel.SetText(string.Empty);
            CountPill.Visible = false;
        }

        var hasThumbnail = !string.IsNullOrWhiteSpace(playlist.ThumbnailUrl);
        MediaStackState.Reset(ThumbnailStack, hasThumbnail);

        if (hasThumbnail)
        {
            var url = playlist.ThumbnailUrl!;
            Bind(ThumbnailPicture, p => p.Paintable)
                .FromAsync(ct => LoadThumbnailAsync(url, ct))
                .LatestWins()
                .Owned()
                .PendingValue(null)
                .OnStateChanged(state =>
                {
                    if (IsRetired)
                        return;

                    _texturePressure.Track(ImagePixbufLoader.EstimateTextureBytes(ThumbnailPicture.Paintable));
                    MediaStackState.Apply(ThumbnailStack, state, ThumbnailPicture.Paintable is not null);
                });
        }

        BindingLifetime.OnRetire(() =>
        {
            _contextMenu?.Dismiss();
            _contextMenu?.SetPlaylist(null);
            ThumbnailPicture.SetPaintable(null);
            _texturePressure.Release();
            ThumbnailStack.VisibleChildName = MediaStackState.Loading;
            TitleLabel.SetText(string.Empty);
            CountLabel.SetText(string.Empty);
            CountPill.Visible = false;
            Card.TooltipText = string.Empty;
        });
    }

    private async Task<Paintable?> LoadThumbnailAsync(string url, CancellationToken ct)
    {
        try
        {
            return await ImagePixbufLoader
                .LoadTextureAsync(thumbnails, url, ThumbnailWidth, ThumbnailHeight, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load thumbnail for channel playlist");
            return null;
        }
    }

    private async Task OpenPlaylistAsync(ChannelPlaylist playlist, CancellationToken ct)
    {
        var result = await Root.ShowDialogAsync<ChannelPlaylistDialog, ChannelPlaylist, PlaybackRequest>(
            Context, playlist, cancellationToken: ct).ConfigureAwait(false);
        if (result is { HasResponse: true, Value: { } request })
            await UiHelpers.PlayAndToastAsync(playback, request, notifications,
                "channel playlist", fallbackTitle: playlist.Title).ConfigureAwait(false);
    }
}