using Giral;
using SilverScreen.Common;
using Dialog = Adw.Dialog;

namespace SilverScreen.Browsing.Channel;

[View]
public sealed partial class ChannelAboutDialog(INotificationService? notifications = null)
    : View<Dialog>
{
    private string? _channelUrl;
    private string? _contactInfo;
    private bool _initialized;
    private ChannelViewState? _pendingState;
    private string? _rssUrl;

    protected override void OnInitialized()
    {
        _initialized = true;
        if (_pendingState is { } state)
            ApplyState(state);
    }

    public void BindState(ChannelViewState state)
    {
        _pendingState = state;
        if (_initialized && !IsRetired)
            ApplyState(state);
    }

    private void ApplyState(ChannelViewState state)
    {
        Root.Title = string.IsNullOrWhiteSpace(state.Name)
            ? "About Channel"
            : $"About {state.Name}";

        var hasDescription = !string.IsNullOrWhiteSpace(state.Description);
        AboutDescriptionGroup.Visible = hasDescription;
        AboutDescriptionLabel.SetText(state.Description?.Trim() ?? string.Empty);

        _channelUrl = string.IsNullOrWhiteSpace(state.Url) ? null : state.Url.Trim();
        AboutChannelLinkRow.Visible = _channelUrl is not null;
        if (_channelUrl is not null)
            AboutChannelLinkRow.Subtitle = _channelUrl;

        _rssUrl = ChannelFormatter.GetRssFeedUrl(state.ChannelId);
        AboutRssRow.Visible = _rssUrl is not null;
        if (_rssUrl is not null)
            AboutRssRow.Subtitle = _rssUrl;

        _contactInfo = ChannelFormatter.ExtractContactInfo(state.Description);
        AboutContactRow.Visible = !string.IsNullOrWhiteSpace(_contactInfo);
        if (!string.IsNullOrWhiteSpace(_contactInfo))
            AboutContactRow.Subtitle = _contactInfo;

        AboutLinksGroup.Visible = AboutChannelLinkRow.Visible || AboutRssRow.Visible || AboutContactRow.Visible;

        var handle = !string.IsNullOrWhiteSpace(state.Handle)
            ? state.Handle
            : ChannelFormatter.ExtractHandle(state.Url);
        AboutHandleRow.Visible = !string.IsNullOrWhiteSpace(handle);
        if (!string.IsNullOrWhiteSpace(handle))
            AboutHandleRow.Subtitle = handle;

        AboutSubscribersRow.Visible = state.SubscriberCount is not null;
        if (state.SubscriberCount is { } subs)
            AboutSubscribersRow.Subtitle = ChannelFormatter.FormatSubscribers(subs);

        AboutDetailsGroup.Visible = AboutHandleRow.Visible || AboutSubscribersRow.Visible;
    }

    private Task OnChannelLinkActivated(CancellationToken ct)
    {
        return string.IsNullOrWhiteSpace(_channelUrl)
            ? Task.CompletedTask
            : UiHelpers.OpenExternalUrlAsync(Root, _channelUrl, notifications);
    }

    private void OnRssFeedActivated()
    {
        if (string.IsNullOrWhiteSpace(_rssUrl))
            return;

        Clipboard.SetText(_rssUrl);
        notifications?.ShowToast("RSS feed URL copied");
    }

    private void OnContactActivated()
    {
        if (string.IsNullOrWhiteSpace(_contactInfo))
            return;

        Clipboard.SetText(_contactInfo);
        notifications?.ShowToast("Contact info copied");
    }
}