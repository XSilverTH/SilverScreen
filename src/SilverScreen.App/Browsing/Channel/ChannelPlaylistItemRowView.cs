using Adw;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Channel;

public sealed record ChannelPlaylistRowItem(
    string Key,
    int Index,
    ChannelPlaylistItem Item,
    Action<VideoSummary> PlayVideo);

[View]
public sealed partial class ChannelPlaylistItemRowView(
    VideoCardServices services,
    IThumbnailService thumbnails,
    ILibraryService? library = null) : View<Bin, ChannelPlaylistRowItem>
{
    private const int ThumbWidth = 256;
    private const int ThumbHeight = 144;
    private static readonly ILogger Logger = Log.ForContext<ChannelPlaylistItemRowView>();
    private readonly NativeMemoryPressure _texturePressure = new();
    private VideoCardContextMenu? _contextMenu;

    protected override void OnInitialized()
    {
        Lifetime.OnRetire(_texturePressure.Dispose);

        _contextMenu = new VideoCardContextMenu(
            Context,
            services.Navigation,
            services.Playback,
            services.Queue,
            services.Notifications,
            Clipboard,
            services.Downloads,
            services.Preferences);
        _contextMenu.AttachTo(RowCard, MoreButton);

        var click = GestureClick.New();
        click.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onReleased = OnRowReleased;
        click.OnReleased += onReleased;
        RowCard.AddController(click);

        var rightClick = GestureClick.New();
        rightClick.Button = 3;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onRightClick = OnRowRightClicked;
        rightClick.OnPressed += onRightClick;
        RowCard.AddController(rightClick);

        var keyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey = OnKeyPressed;
        keyController.OnKeyPressed += onKey;
        RowCard.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            click.OnReleased -= onReleased;
            RowCard.RemoveController(click);
            rightClick.OnPressed -= onRightClick;
            RowCard.RemoveController(rightClick);
            keyController.OnKeyPressed -= onKey;
            RowCard.RemoveController(keyController);
            _contextMenu.Dispose();
            _contextMenu = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var row = ViewModel;
        IndexLabel.SetText(row.Index.ToString());
        _contextMenu?.Dismiss();

        if (row.Item.Video is { } video)
        {
            var title = string.IsNullOrWhiteSpace(row.Item.Title) ? video.Title : row.Item.Title;
            TitleLabel.SetText(title);
            RowCard.SetCssClass("playlist-track-unavailable", false);
            RowCard.TooltipText = title;
            ActionsBox.Visible = true;
            _contextMenu?.SetVideo(video);

            var meta = FormatMetadata(video);
            MetaLabel.SetText(meta);
            MetaLabel.Visible = meta.Length > 0;

            var badge = VideoCardFormatting.FormatThumbnailBadge(video);
            DurationLabel.SetText(badge);
            DurationLabel.Visible = badge.Length > 0;

            DownloadedPill.Visible = library?.ContainsPlayable(video.Id) == true;
            FallbackIcon.IconName = "video-x-generic-symbolic";
            ThumbPicture.AlternativeText = $"{title} thumbnail";

            MediaStackState.Reset(ThumbStack, true);
            Bind(ThumbPicture, p => p.Paintable)
                .FromAsync(ct => LoadThumbnailAsync(video, ct))
                .LatestWins()
                .Owned()
                .PendingValue(null)
                .OnStateChanged(state =>
                {
                    if (IsRetired)
                        return;

                    _texturePressure.Track(ImagePixbufLoader.EstimateTextureBytes(ThumbPicture.Paintable));
                    MediaStackState.Apply(ThumbStack, state, ThumbPicture.Paintable is not null);
                });
        }
        else
        {
            var unavailableTitle = string.IsNullOrWhiteSpace(row.Item.Title) ? "Unavailable video" : row.Item.Title;
            var reason = string.IsNullOrWhiteSpace(row.Item.UnavailableReason) ||
                         row.Item.UnavailableReason == unavailableTitle
                ? "Unavailable"
                : row.Item.UnavailableReason;

            TitleLabel.SetText(unavailableTitle);
            MetaLabel.SetText(reason);
            MetaLabel.Visible = true;
            RowCard.SetCssClass("playlist-track-unavailable", true);
            RowCard.TooltipText = $"{unavailableTitle} ({reason})";
            ActionsBox.Visible = false;
            DurationLabel.Visible = false;
            DownloadedPill.Visible = false;
            FallbackIcon.IconName = "dialog-warning-symbolic";
            _contextMenu?.SetVideo(null);
            MediaStackState.Reset(ThumbStack, false);
        }

        BindingLifetime.OnRetire(() =>
        {
            _contextMenu?.Dismiss();
            _contextMenu?.SetVideo(null);
            ThumbPicture.SetPaintable(null);
            _texturePressure.Release();
            ThumbStack.VisibleChildName = MediaStackState.Loading;
            DurationLabel.Visible = false;
            DownloadedPill.Visible = false;
            ActionsBox.Visible = false;
            RowCard.SetCssClass("playlist-track-unavailable", false);
        });
    }

    private static string FormatMetadata(VideoSummary video)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(video.DisplayChannelName))
            parts.Add(video.DisplayChannelName);
        if (video.ViewCount is { } views)
        {
            var formatted = VideoCardFormatting.FormatViewCount(views);
            if (!string.IsNullOrEmpty(formatted))
                parts.Add(formatted);
        }
        if (video.PublishedAt is { } publishedAt)
            parts.Add(VideoCardFormatting.FormatUploadAge(publishedAt, DateTimeOffset.Now));
        else if (video.ApproximateUploadDate is { } uploadDate)
            parts.Add(VideoCardFormatting.FormatUploadAge(uploadDate, DateOnly.FromDateTime(DateTime.Now)));
        return string.Join(" · ", parts);
    }

    private async Task<Paintable?> LoadThumbnailAsync(VideoSummary video, CancellationToken ct)
    {
        try
        {
            return await ImagePixbufLoader
                .LoadVideoThumbnailTextureAsync(thumbnails, video, ThumbWidth, ThumbHeight, library, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load playlist item thumbnail");
            return null;
        }
    }

    private void OnQueueClicked()
    {
        if (TryGetViewModel(out var row) && row.Item.Video is { } video)
            _contextMenu?.AddToQueue(video);
    }

    private void OnRowReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (!TryGetViewModel(out var row) || row.Item.Video is not { } video)
            return;

        row.PlayVideo(video);
    }

    private void OnRowRightClicked(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        if (!TryGetViewModel(out var row) || row.Item.Video is null)
            return;

        sender.SetState(EventSequenceState.Claimed);
        _contextMenu?.ShowAt((int)args.X, (int)args.Y);
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || !TryGetViewModel(out var row) || row.Item.Video is not { } video)
            return false;

        switch (args.Keyval)
        {
            case Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space:
                row.PlayVideo(video);
                return true;
            case Constants.KEY_Menu:
            case Constants.KEY_F10 when (args.State & ModifierType.ShiftMask) != 0:
                _contextMenu?.ShowAt();
                return true;
            default:
                return false;
        }
    }
}
