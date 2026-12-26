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
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;
using SilverScreen.Player;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Channel;

[View]
public sealed partial class ChannelPlaylistCardView(
    IThumbnailService thumbnails,
    IChannelPlaylistsService playlists,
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

        var click = GestureClick.New();
        click.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onReleased = OnCardReleased;
        click.OnReleased += onReleased;
        Card.AddController(click);

        var rightClick = GestureClick.New();
        rightClick.Button = 3;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onRightClick = OnCardRightClicked;
        rightClick.OnPressed += onRightClick;
        Card.AddController(rightClick);

        var keyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey = OnKeyPressed;
        keyController.OnKeyPressed += onKey;
        Card.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            click.OnReleased -= onReleased;
            Card.RemoveController(click);
            rightClick.OnPressed -= onRightClick;
            Card.RemoveController(rightClick);
            keyController.OnKeyPressed -= onKey;
            Card.RemoveController(keyController);
            _contextMenu.Dispose();
            _contextMenu = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var playlist = ViewModel;
        var title = string.IsNullOrWhiteSpace(playlist.Title) ? "Untitled playlist" : playlist.Title;
        var countText = ChannelPlaylistRow.FormatItemCount(playlist.ItemCount);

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

    private void OnCardReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (TryGetViewModel(out var playlist))
            ViewAsync.Run(ct => OpenPlaylistAsync(playlist, ct));
    }

    private void OnCardRightClicked(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        if (!HasViewModel)
            return;
        sender.SetState(EventSequenceState.Claimed);
        _contextMenu?.ShowAt((int)args.X, (int)args.Y);
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || !TryGetViewModel(out var playlist))
            return false;

        switch (args.Keyval)
        {
            case Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space:
                ViewAsync.Run(ct => OpenPlaylistAsync(playlist, ct));
                return true;
            case Constants.KEY_Menu:
            case Constants.KEY_F10 when (args.State & ModifierType.ShiftMask) != 0:
                _contextMenu?.ShowAt();
                return true;
            default:
                return false;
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
