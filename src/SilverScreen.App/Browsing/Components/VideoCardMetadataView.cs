using System.Globalization;
using Gdk;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Components;

[View(Composable = true)]
public sealed partial class VideoCardMetadataView(
    INavigationService navigation,
    IThumbnailService thumbnails,
    IYouTubeMediaResolver mediaResolver)
    : View<Overlay, VideoSummary>
{
    private ChannelPickerPopover? _channelPicker;

    public MenuButton MenuButton => Menu;
    public event Action? ContextMenuRequested;

    protected override void OnInitialized()
    {
        var channelClick = GestureClick.New();
        channelClick.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onClick = OnChannelReleased;
        channelClick.OnReleased += onClick;
        ChannelTrigger.AddController(channelClick);

        var channelKey = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey =
            OnChannelKeyPressed;
        channelKey.OnKeyPressed += onKey;
        ChannelTrigger.AddController(channelKey);

        Lifetime.OnRetire(() =>
        {
            channelClick.OnReleased -= onClick;
            ChannelTrigger.RemoveController(channelClick);
            channelKey.OnKeyPressed -= onKey;
            ChannelTrigger.RemoveController(channelKey);
            _channelPicker?.Dispose();
            _channelPicker = null;
            ContextMenuRequested = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var video = ViewModel;
        _channelPicker?.Dismiss();
        Title.SetText(video.Title);
        Title.TooltipText = video.Title;
        Channel.SetText(video.DisplayChannelName);
        ChannelChevron.Visible = video.IsMultiChannel;
        ChannelTrigger.TooltipText = video.IsMultiChannel ? "Show channels" : null;

        var isReplayOrUpload = video.BroadcastState is VideoBroadcastState.None or VideoBroadcastState.Replay;
        var hasViewCount = false;
        if (isReplayOrUpload && video.ViewCount is { } views and >= 0)
        {
            ViewCount.SetText(VideoCardFormatting.FormatViewCount(views));
            ViewCount.TooltipText = VideoCardFormatting.FormatExactViewCount(views);
            ViewCount.Visible = true;
            hasViewCount = true;
        }
        else
        {
            ViewCount.SetText(string.Empty);
            ViewCount.TooltipText = string.Empty;
            ViewCount.Visible = false;
        }

        var hasUploadDate = false;
        if (video.BroadcastState == VideoBroadcastState.Upcoming && video.ScheduledStartTime is { } start)
        {
            var schedule = VideoCardFormatting.FormatScheduledStart(start);
            UploadDate.SetText(schedule);
            UploadDate.TooltipText = schedule;
            UploadDate.Visible = true;
            hasUploadDate = true;
        }
        else if (isReplayOrUpload && video.PublishedAt is { } publishedAt)
        {
            UploadDate.SetText(VideoCardFormatting.FormatUploadAge(publishedAt, DateTimeOffset.Now));
            UploadDate.TooltipText =
                $"Published: {publishedAt.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture)}";
            UploadDate.Visible = true;
            hasUploadDate = true;
        }
        else if (isReplayOrUpload && video.ApproximateUploadDate is { } uploadDate)
        {
            UploadDate.SetText(VideoCardFormatting.FormatUploadAge(uploadDate, DateOnly.FromDateTime(DateTime.Now)));
            UploadDate.TooltipText = $"Published: {uploadDate.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)}";
            UploadDate.Visible = true;
            hasUploadDate = true;
        }
        else
        {
            UploadDate.SetText(string.Empty);
            UploadDate.TooltipText = string.Empty;
            UploadDate.Visible = false;
        }

        StatsSeparator.Visible = hasViewCount && hasUploadDate;
        Stats.Visible = hasViewCount || hasUploadDate;

        BindingLifetime.OnRetire(() =>
        {
            _channelPicker?.Dismiss();
            Title.SetText(string.Empty);
            Title.TooltipText = string.Empty;
            Channel.SetText(string.Empty);
            ChannelChevron.Visible = false;
            ChannelTrigger.TooltipText = null;
            ViewCount.SetText(string.Empty);
            ViewCount.TooltipText = string.Empty;
            ViewCount.Visible = false;
            StatsSeparator.Visible = false;
            UploadDate.SetText(string.Empty);
            UploadDate.TooltipText = string.Empty;
            UploadDate.Visible = false;
            Stats.Visible = false;
        });
    }

    private void OnChannelReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (!HasViewModel)
            return;
        sender.SetState(EventSequenceState.Claimed);
        OpenChannelOrPicker();
    }

    private bool OnChannelKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || !HasViewModel)
            return false;

        switch (args.Keyval)
        {
            case Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space:
                OpenChannelOrPicker();
                return true;
            case Constants.KEY_Menu:
            case Constants.KEY_F10 when (args.State & ModifierType.ShiftMask) != 0:
                ContextMenuRequested?.Invoke();
                return true;
            default:
                return false;
        }
    }

    private void OpenChannelOrPicker()
    {
        if (!TryGetViewModel(out var video))
            return;

        if (video.IsMultiChannel)
        {
            ShowChannelPicker(video.Channels);
            return;
        }

        if (VideoChannel.IsNavigableUrl(video.ChannelUrl))
        {
            navigation.NavigateToChannel(video.ChannelUrl!, video.ChannelName);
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
            Context,
            thumbnails,
            ch => navigation.NavigateToChannel(ch.Url, ch.Name));
        _channelPicker.Show(ChannelTrigger, channels, resolveFallbackAsync, displayedByline);
    }

    private async Task<IReadOnlyList<VideoChannel>> ResolveChannelsFallbackAsync(string videoId, CancellationToken ct)
    {
        var result = await mediaResolver.GetVideoDetailsAsync(videoId, cancellationToken: ct).ConfigureAwait(false);
        if (!result.IsSuccess || result.Details is not { } details)
            return [];

        if (details.Channels is { Count: > 0 } resolved)
            return resolved;

        if (VideoChannel.IsNavigableUrl(details.ChannelUrl))
            return
            [
                new VideoChannel(details.ChannelName, details.ChannelUrl!, details.ChannelHandle, null,
                    details.SubscriberCount, details.IsChannelVerified)
            ];

        return [];
    }
}