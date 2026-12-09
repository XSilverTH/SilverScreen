using System.Globalization;
using Gdk;
using Giral;
using Gtk;
using SilverScreen.Core.Domain;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Components;

[View(Composable = true)]
public sealed partial class VideoCardMetadataView(INavigationService navigation)
    : View<Overlay, VideoSummary>
{
    public MenuButton MenuButton => Menu;
    public event Action? ContextMenuRequested;

    protected override void OnInitialized()
    {
        var channelClick = GestureClick.New();
        channelClick.Button = 1;
        GObject.SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onClick = OnChannelReleased;
        channelClick.OnReleased += onClick;
        Channel.AddController(channelClick);

        var channelKey = EventControllerKey.New();
        GObject.ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey = OnChannelKeyPressed;
        channelKey.OnKeyPressed += onKey;
        Channel.AddController(channelKey);

        Lifetime.OnRetire(() =>
        {
            channelClick.OnReleased -= onClick;
            Channel.RemoveController(channelClick);
            channelKey.OnKeyPressed -= onKey;
            Channel.RemoveController(channelKey);
            ContextMenuRequested = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var video = ViewModel;
        Title.SetText(video.Title);
        Title.TooltipText = video.Title;
        Channel.SetText(video.ChannelName);

        if (video.PublishedAt is { } publishedAt)
        {
            UploadDate.SetText(VideoCardFormatting.FormatUploadAge(publishedAt, DateTimeOffset.Now));
            UploadDate.TooltipText =
                $"Published: {publishedAt.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture)}";
            UploadDate.Visible = true;
        }
        else if (video.ApproximateUploadDate is { } uploadDate)
        {
            UploadDate.SetText(VideoCardFormatting.FormatUploadAge(uploadDate, DateOnly.FromDateTime(DateTime.Now)));
            UploadDate.TooltipText = $"Published: {uploadDate.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)}";
            UploadDate.Visible = true;
        }
        else
        {
            UploadDate.SetText(string.Empty);
            UploadDate.TooltipText = string.Empty;
            UploadDate.Visible = false;
        }

        BindingLifetime.OnRetire(() =>
        {
            Title.SetText(string.Empty);
            Title.TooltipText = string.Empty;
            Channel.SetText(string.Empty);
            UploadDate.SetText(string.Empty);
            UploadDate.TooltipText = string.Empty;
            UploadDate.Visible = false;
        });
    }

    private void OnChannelReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (!HasViewModel)
            return;
        sender.SetState(EventSequenceState.Claimed);
        NavigateToChannel();
    }

    private bool OnChannelKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || !HasViewModel)
            return false;

        switch (args.Keyval)
        {
            case Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space:
                NavigateToChannel();
                return true;
            case Constants.KEY_Menu:
            case Constants.KEY_F10 when (args.State & ModifierType.ShiftMask) != 0:
                ContextMenuRequested?.Invoke();
                return true;
            default:
                return false;
        }
    }

    public void NavigateToChannel()
    {
        if (TryGetViewModel(out var video) &&
            video is { ChannelUrl: { } url, ChannelName: { } name } &&
            !string.IsNullOrWhiteSpace(url) &&
            !url.Contains("UC0000000000000000000000", StringComparison.OrdinalIgnoreCase))
        {
            navigation.NavigateToChannel(url, name);
        }
    }
}
