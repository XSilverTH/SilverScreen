using Adw;
using Gdk;
using Gio;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Queue;
using Constants = Gdk.Constants;
using File = System.IO.File;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Downloads;

[View]
public sealed partial class LibraryItemCardView(
    ILibraryService library,
    IThumbnailService thumbnails,
    INavigationService navigation,
    IPlaybackModeRoutingService playback,
    IQueueService queue,
    INotificationService notifications)
    : View<Bin, LibraryEntry>
{
    private const int CardWidth = 336, ThumbnailHeight = 189;
    private static readonly ILogger Logger = Log.ForContext<LibraryItemCardView>();
    private readonly NativeMemoryPressure _texturePressure = new();

    private ChannelPickerPopover? _channelPicker;
    private Menu? _menuModel;
    private PopoverMenu? _popoverMenu;

    protected override void OnInitialized()
    {
        _menuModel = NativeMenu.Create(Commands)
            .Item("Play", "libcard.play")
            .Item("Open in other player", "libcard.play-alternate")
            .Item("Add to queue", "libcard.add-to-queue")
            .Item("Open containing folder", "libcard.open-folder")
            .Item("Open channel", "libcard.open-channel")
            .Item("Remove from Library", "libcard.remove-index")
            .Item("Delete file from disk", "libcard.delete-disk")
            .Menu;

        MenuButton.MenuModel = _menuModel;

        var click = GestureClick.New();
        click.Button = 0;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onReleased = OnCardReleased;
        click.OnReleased += onReleased;
        Card.AddController(click);

        var rightClick = GestureClick.New();
        rightClick.Button = 3;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onRightPressed = OnCardRightClicked;
        rightClick.OnPressed += onRightPressed;
        Card.AddController(rightClick);

        var channelClick = GestureClick.New();
        channelClick.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onChannelReleased = OnChannelClicked;
        channelClick.OnReleased += onChannelReleased;
        ChannelTrigger.AddController(channelClick);

        var key = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKeyPressed =
            OnKeyPressed;
        key.OnKeyPressed += onKeyPressed;
        Card.AddController(key);

        Lifetime.OnRetire(() =>
        {
            click.OnReleased -= onReleased;
            Card.RemoveController(click);

            rightClick.OnPressed -= onRightPressed;
            Card.RemoveController(rightClick);

            channelClick.OnReleased -= onChannelReleased;
            ChannelTrigger.RemoveController(channelClick);

            key.OnKeyPressed -= onKeyPressed;
            Card.RemoveController(key);

            _channelPicker?.Dispose();
            _channelPicker = null;
            _texturePressure.Dispose();

            if (_popoverMenu is null) return;
            _popoverMenu.Popdown();
            _popoverMenu.Unparent();
            _popoverMenu = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var entry = ViewModel;

        var actions = ItemActions("libcard");
        actions.Add("play", () => Play(entry, false));
        actions.Add("play-alternate", () => Play(entry, true));
        actions.Add("add-to-queue", () => AddToQueue(entry));
        actions.Add("open-folder", () => OpenContainingFolder(entry));
        actions.Add("open-channel", () => OpenChannel(entry));
        actions.Add("remove-index", () => library.RemoveAsync(entry.Video.Id).FireAndForget(Logger));
        actions.Add("delete-disk", () => ConfirmDeleteFromDiskAsync(entry).FireAndForget(Logger));

        TitleLabel.SetText(entry.Video.Title);
        ChannelLabel.SetText(entry.Video.DisplayChannelName);
        ChannelChevron.Visible = entry.Video.IsMultiChannel;
        ChannelTrigger.TooltipText = entry.Video.IsMultiChannel ? "Show channels" : null;
        DurationLabel.SetText(VideoCardFormatting.FormatDuration(entry.Video.Duration));
        SizeLabel.SetText(DownloadActionHelper.FormatBytes(entry.FileSizeBytes));

        var isAvailable = entry.IsFileAvailable(library.LibraryDirectory);
        FormatPill.RemoveCssClass("library-missing-badge");
        if (!isAvailable)
        {
            FormatPill.AddCssClass("library-missing-badge");
            FormatPill.SetText("Missing file");
        }
        else
        {
            var badge = string.IsNullOrWhiteSpace(entry.Container)
                ? entry.QualityLabel
                : $"{entry.QualityLabel} · {entry.Container}";
            FormatPill.SetText(badge);
        }

        Card.TooltipText = $"{entry.Video.Title} — {entry.Video.DisplayChannelName}";

        MediaStackState.Reset(ThumbStack, true);
        Bind(ThumbPicture, p => p.Paintable)
            .FromAsync(ct => LoadThumbnailAsync(entry, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                {
                    _texturePressure.Track(ImagePixbufLoader.EstimateTextureBytes(ThumbPicture.Paintable));
                    MediaStackState.Apply(ThumbStack, state, ThumbPicture.Paintable is not null);
                }
            });

        BindingLifetime.OnRetire(() =>
        {
            _popoverMenu?.Popdown();
            _channelPicker?.Dismiss();
            ChannelChevron.Visible = false;
            ChannelTrigger.TooltipText = null;
            ThumbPicture.SetPaintable(null);
            _texturePressure.Release();
            ThumbStack.VisibleChildName = MediaStackState.Loading;
        });
    }

    private async Task<Paintable?> LoadThumbnailAsync(LibraryEntry entry, CancellationToken ct)
    {
        try
        {
            var localThumb = entry.ResolveThumbnailPath(library.LibraryDirectory);
            if (string.IsNullOrWhiteSpace(localThumb) || !File.Exists(localThumb))
            {
                var fetched = await thumbnails.GetThumbnailAsync(entry.Video, ct).ConfigureAwait(false);
                localThumb = fetched?.LocalPath;
            }

            if (string.IsNullOrWhiteSpace(localThumb) || !File.Exists(localThumb))
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(
                localThumb, CardWidth, ThumbnailHeight, ct).ConfigureAwait(false);
            return pixbuf is not null ? Texture.NewForPixbuf(pixbuf) : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private void Play(LibraryEntry entry, bool alternate)
    {
        if (!entry.IsFileAvailable(library.LibraryDirectory))
        {
            notifications.ShowToast("Downloaded file is missing from disk.");
            return;
        }

        var playable = entry.ToPlayableVideoSummary(library.LibraryDirectory);
        PlayInternalAsync(playable, alternate).FireAndForget(Logger);
    }

    private async Task PlayInternalAsync(VideoSummary video, bool alternate)
    {
        try
        {
            var result = alternate
                ? await playback.PlayAlternateAsync(new PlaybackRequest([video])).ConfigureAwait(false)
                : await playback.PlayAsync(new PlaybackRequest([video])).ConfigureAwait(false);
            if (!PlaybackResult.IsSuccessStatus(result))
                notifications.ShowToast(result);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to play Library item");
            notifications.ShowToast($"Could not play “{video.Title}”.");
        }
    }

    private void AddToQueue(LibraryEntry entry)
    {
        var video = entry.IsFileAvailable(library.LibraryDirectory)
            ? entry.ToPlayableVideoSummary(library.LibraryDirectory)
            : entry.Video;
        queue.Add(video);
        notifications.ShowToast($"Added “{entry.Video.Title}” to queue");
    }

    private void OpenContainingFolder(LibraryEntry entry)
    {
        var filePath = entry.ResolveFilePath(library.LibraryDirectory);
        var folder = Path.GetDirectoryName(filePath) ?? library.LibraryDirectory;
        if (!Directory.Exists(folder))
            return;

        try
        {
            var uri = new Uri(folder.EndsWith(Path.DirectorySeparatorChar)
                ? folder
                : folder + Path.DirectorySeparatorChar);
            Launcher.LaunchAsync(uri).FireAndForget(Logger);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to open containing folder {Folder}", folder);
        }
    }

    private void OpenChannel(LibraryEntry entry)
    {
        if (entry.Video.IsMultiChannel)
        {
            _channelPicker ??= new ChannelPickerPopover(
                Context,
                thumbnails,
                ch => navigation.NavigateToChannel(ch.Url, ch.Name));
            _channelPicker.Show(ChannelTrigger, entry.Video.Channels);
            return;
        }

        if (VideoChannel.IsNavigableUrl(entry.Video.ChannelUrl))
            navigation.NavigateToChannel(entry.Video.ChannelUrl!, entry.Video.ChannelName);
    }

    private async Task ConfirmDeleteFromDiskAsync(LibraryEntry entry)
    {
        var result = await Root.CreateDialogs(Context).ShowAsync(
            "Delete downloaded file?",
            $"“{entry.Video.Title}” will be removed from your Library and deleted from disk.",
            [
                new DialogResponse<bool>("cancel", "Cancel", false),
                new DialogResponse<bool>("delete", "Delete", true, ResponseAppearance.Destructive)
            ]);

        if (result is { HasResponse: true, Value: true })
            await library.RemoveAsync(entry.Video.Id, true).ConfigureAwait(false);
    }

    private void OnCardReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (!TryGetViewModel(out var e))
            return;
        if (sender.GetCurrentButton() == 1)
            Play(e, false);
        else if (sender.GetCurrentButton() == 2)
            AddToQueue(e);
    }

    private PopoverMenu? EnsurePopoverMenu()
    {
        if (_popoverMenu is not null || _menuModel is null)
            return _popoverMenu;

        _popoverMenu = PopoverMenu.NewFromModel(_menuModel);
        _popoverMenu.HasArrow = false;
        _popoverMenu.SetParent(Card);
        return _popoverMenu;
    }

    private void OnCardRightClicked(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        if (!TryGetViewModel(out _) || EnsurePopoverMenu() is not { } popover)
            return;
        sender.SetState(EventSequenceState.Claimed);
        popover.SetPointingTo(new Rectangle
        {
            X = (int)args.X,
            Y = (int)args.Y,
            Width = 1,
            Height = 1
        });
        popover.Popup();
    }

    private void OnChannelClicked(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (!TryGetViewModel(out var e))
            return;
        sender.SetState(EventSequenceState.Claimed);
        OpenChannel(e);
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || !TryGetViewModel(out var entry))
            return false;

        switch (args.Keyval)
        {
            case Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space:
                Play(entry, false);
                return true;
            case Constants.KEY_Menu or Constants.KEY_F10 when (args.State & ModifierType.ShiftMask) != 0:
                if (EnsurePopoverMenu() is not { } popover) return true;
                popover.SetPointingTo(new Rectangle
                {
                    X = Math.Max(0, Card.GetWidth() / 2),
                    Y = Math.Max(0, Card.GetHeight() / 2),
                    Width = 1,
                    Height = 1
                });
                popover.Popup();

                return true;
            default:
                return false;
        }
    }
}