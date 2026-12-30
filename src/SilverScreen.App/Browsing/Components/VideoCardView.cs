using System.Globalization;
using Adw;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Components;

[View]
public sealed partial class VideoCardView(
    VideoCardServices services,
    IYouTubeMediaResolver mediaResolver)
    : View<Bin, VideoSummary>
{
    private const int CardWidth = 336, ThumbnailHeight = 189;
    private static readonly ILogger Logger = Log.ForContext<VideoCardView>();
    private readonly NativeMemoryPressure _texturePressure = new();
    private ChannelPickerPopover? _channelPicker;
    private VideoCardContextMenu? _contextMenu;

    protected override void OnInitialized()
    {
        _contextMenu = new VideoCardContextMenu(
            Context, services.Navigation, services.Playback, services.Queue,
            services.Notifications, Clipboard, services.Downloads, services.Preferences);
        _contextMenu.AttachTo(Card, Menu);

        if (services.Library is { } library)
        {
            library.LibraryChanged += OnLibraryChanged;
            Lifetime.OnRetire(() => library.LibraryChanged -= OnLibraryChanged);
        }

        CardInputHelper.Attach(
            Card, Lifetime,
            () =>
            {
                if (TryGetViewModel(out var v)) _contextMenu?.Play(v);
            },
            () =>
            {
                if (TryGetViewModel(out var v)) _contextMenu?.AddToQueue(v);
            },
            (x, y) =>
            {
                if (HasViewModel) _contextMenu?.ShowAt(x, y);
            },
            () =>
            {
                if (HasViewModel) _contextMenu?.ShowAt();
            });

        var cardKey = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onCardKey =
            (_, args) =>
            {
                if (IsRetired || !TryGetViewModel(out var v) || args.Keyval is not (Constants.KEY_c or Constants.KEY_C))
                    return false;
                _contextMenu?.OpenChannel(v);
                return true;
            };
        cardKey.OnKeyPressed += onCardKey;
        Card.AddController(cardKey);

        var channelClick = GestureClick.New();
        channelClick.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onChannelClick = (sender, _) =>
        {
            if (!HasViewModel) return;
            sender.SetState(EventSequenceState.Claimed);
            OpenChannelOrPicker();
        };
        channelClick.OnReleased += onChannelClick;
        ChannelTrigger.AddController(channelClick);

        CardInputHelper.Attach(
            ChannelTrigger, Lifetime,
            OpenChannelOrPicker,
            onKeyboardContextMenu: () => _contextMenu?.ShowAt());

        Lifetime.OnRetire(() =>
        {
            cardKey.OnKeyPressed -= onCardKey;
            Card.RemoveController(cardKey);
            channelClick.OnReleased -= onChannelClick;
            ChannelTrigger.RemoveController(channelClick);
            _texturePressure.Dispose();
            _channelPicker?.Dispose();
            _channelPicker = null;
            _contextMenu.Dispose();
            _contextMenu = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var video = ViewModel;
        _contextMenu?.Dismiss();
        _contextMenu?.SetVideo(video);
        _channelPicker?.Dismiss();
        Card.TooltipText = VideoCardFormatting.FormatCardTooltip(video);

        var badge = VideoCardFormatting.FormatThumbnailBadge(video);
        Duration.SetText(badge);
        Duration.Visible = badge.Length > 0;
        Duration.SetCssClass("media-overlay-pill-live", video.BroadcastState == VideoBroadcastState.Live);
        ThumbnailPicture.AlternativeText = $"{video.Title} thumbnail";

        var fraction = video.PlaybackProgress?.WatchedFraction;
        WatchedProgress.SetVisible(fraction is > 0);
        WatchedProgress.Fraction = fraction is > 0 ? fraction.Value : 0;
        DownloadedPill.SetVisible(services.Library?.ContainsPlayable(video.Id) == true);

        MediaStackState.Reset(ThumbnailStack, true);
        Bind(ThumbnailPicture, p => p.Paintable)
            .FromAsync(ct => LoadThumbnailAsync(video, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (IsRetired) return;
                _texturePressure.Track(ImagePixbufLoader.EstimateTextureBytes(ThumbnailPicture.Paintable));
                MediaStackState.Apply(ThumbnailStack, state, ThumbnailPicture.Paintable is not null);
            });

        Title.SetText(video.Title);
        Title.TooltipText = video.Title;
        Channel.SetText(video.DisplayChannelName);
        ChannelChevron.Visible = video.IsMultiChannel;
        ChannelTrigger.TooltipText = video.IsMultiChannel ? "Show channels" : null;

        var isReplayOrUpload = video.BroadcastState is VideoBroadcastState.None or VideoBroadcastState.Replay;
        var hasViews = isReplayOrUpload && video.ViewCount is >= 0;
        ViewCount.Visible = hasViews;
        if (hasViews)
        {
            ViewCount.SetText(VideoCardFormatting.FormatViewCount(video.ViewCount!.Value));
            ViewCount.TooltipText = VideoCardFormatting.FormatExactViewCount(video.ViewCount.Value);
        }

        string? dateText = null, dateTooltip = null;
        if (video.BroadcastState == VideoBroadcastState.Upcoming && video.ScheduledStartTime is { } start)
        {
            dateText = dateTooltip = VideoCardFormatting.FormatScheduledStart(start);
        }
        else if (isReplayOrUpload && video.PublishedAt is { } publishedAt)
        {
            dateText = VideoCardFormatting.FormatUploadAge(publishedAt, DateTimeOffset.Now);
            dateTooltip = $"Published: {publishedAt.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture)}";
        }
        else if (isReplayOrUpload && video.ApproximateUploadDate is { } uploadDate)
        {
            dateText = VideoCardFormatting.FormatUploadAge(uploadDate, DateOnly.FromDateTime(DateTime.Now));
            dateTooltip = $"Published: {uploadDate.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)}";
        }

        var hasDate = dateText is not null;
        UploadDate.Visible = hasDate;
        if (hasDate)
        {
            UploadDate.SetText(dateText!);
            UploadDate.TooltipText = dateTooltip;
        }

        StatsSeparator.Visible = hasViews && hasDate;
        Stats.Visible = hasViews || hasDate;

        BindingLifetime.OnRetire(() =>
        {
            _contextMenu?.Dismiss();
            _contextMenu?.SetVideo(null);
            _channelPicker?.Dismiss();
            ThumbnailPicture.SetPaintable(null);
            _texturePressure.Release();
            ThumbnailStack.VisibleChildName = MediaStackState.Loading;
        });
    }

    private async Task<Paintable?> LoadThumbnailAsync(VideoSummary video, CancellationToken ct)
    {
        try
        {
            return await ImagePixbufLoader.LoadVideoThumbnailTextureAsync(
                services.Thumbnails, video, CardWidth, ThumbnailHeight, services.Library, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load thumbnail for video");
            return null;
        }
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(() =>
        {
            if (TryGetViewModel(out var video))
                DownloadedPill.SetVisible(services.Library?.ContainsPlayable(video.Id) == true);
        });
    }

    private void OpenChannelOrPicker()
    {
        if (!TryGetViewModel(out var video)) return;

        if (video.IsMultiChannel)
        {
            ShowChannelPicker(video.Channels);
            return;
        }

        if (VideoChannel.IsNavigableUrl(video.ChannelUrl))
        {
            services.Navigation.NavigateToChannel(video.ChannelUrl!, video.ChannelName);
            return;
        }

        if (!string.IsNullOrWhiteSpace(video.Id))
            ShowChannelPicker([], ct => ResolveChannelsFallbackAsync(video.Id, ct), video.DisplayChannelName);
    }

    private void ShowChannelPicker(
        IReadOnlyList<VideoChannel> channels,
        Func<CancellationToken, Task<IReadOnlyList<VideoChannel>>>? resolveFallbackAsync = null,
        string? displayedByline = null)
    {
        _channelPicker ??= new ChannelPickerPopover(
            Context, services.Thumbnails, ch => services.Navigation.NavigateToChannel(ch.Url, ch.Name));
        _channelPicker.Show(ChannelTrigger, channels, resolveFallbackAsync, displayedByline);
    }

    private async Task<IReadOnlyList<VideoChannel>> ResolveChannelsFallbackAsync(string videoId, CancellationToken ct)
    {
        var result = await mediaResolver.GetVideoDetailsAsync(videoId, cancellationToken: ct).ConfigureAwait(false);
        if (!result.IsSuccess || result.Details is not { } details)
            return [];

        if (details.Channels is { Count: > 0 } resolved)
            return resolved;

        return VideoChannel.IsNavigableUrl(details.ChannelUrl)
            ?
            [
                new VideoChannel(details.ChannelName, details.ChannelUrl!, details.ChannelHandle, null,
                    details.SubscriberCount, details.IsChannelVerified)
            ]
            : [];
    }
}