using Giral;
using Gtk;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelAboutPopoverView(ChannelViewModel viewModel)
    : View<Box, ChannelViewModel>(viewModel)
{
    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.State, Render);
    }

    private void Render(ChannelViewState state)
    {
        AboutChannelTitle.SetText(state.Name);

        var handle = ChannelFormatter.ExtractHandle(state.Url);
        var hasHandle = !string.IsNullOrWhiteSpace(handle);
        AboutHandleLabel.Visible = hasHandle;
        if (hasHandle)
            AboutHandleLabel.SetText($"Handle: {handle}");

        AboutSubscribersLabel.Visible = state.SubscriberCount is not null;
        if (state.SubscriberCount is { } subs)
            AboutSubscribersLabel.SetText($"Subscribers: {ChannelFormatter.FormatSubscribers(subs)}");

        var hasUrl = !string.IsNullOrWhiteSpace(state.Url);
        AboutChannelLink.Visible = hasUrl;
        AboutLinksSection.Visible = hasUrl;
        if (hasUrl)
        {
            AboutChannelLink.SetUri(state.Url!);
            AboutChannelLink.SetLabel(state.Url!);
        }

        var contactInfo = ChannelFormatter.ExtractContactInfo(state.Description);
        AboutContactSection.Visible = !string.IsNullOrWhiteSpace(contactInfo);
        AboutContactLabel.SetText(contactInfo ?? string.Empty);

        var hasDescription = !string.IsNullOrWhiteSpace(state.Description);
        AboutDescriptionSection.Visible = hasDescription;
        AboutDescriptionLabel.SetText(state.Description ?? string.Empty);
    }
}
