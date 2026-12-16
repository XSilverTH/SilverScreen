using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Browsing.Subscriptions;
using SilverScreen.Core.Common;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Subscriptions;

[View(Composable = true)]
public sealed partial class SubscriptionsChannelBarView(
    SubscriptionsViewModel viewModel,
    SubscriptionsBarActions barActions)
    : View<Revealer>
{
    private static readonly ILogger Logger = Log.ForContext<SubscriptionsChannelBarView>();
    private CollectionModel<SubscribedChannel, string>? _channelModel;
    private bool? _lastAllSelected;

    protected override void OnInitialized()
    {
        barActions.FocusAllButton = () => AllChannelButton.GrabFocus();

        var allKeyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKeyPressed =
            (_, e) => e.Keyval == Constants.KEY_Right && (_channelModel?.Count ?? 0) > 0 && ChannelBarList.GrabFocus();
        allKeyController.OnKeyPressed += onKeyPressed;
        AllChannelButton.AddController(allKeyController);
        Lifetime.OnRetire(() =>
        {
            allKeyController.OnKeyPressed -= onKeyPressed;
            AllChannelButton.RemoveController(allKeyController);
        });

        _channelModel = new CollectionModel<SubscribedChannel, string>(Lifetime, GetChannelKey);
        ViewBindings.BindItems(ChannelBarList)
            .ItemsSource(_channelModel)
            .Selection(ItemSelectionMode.None)
            .Template<SubscriptionsChannelPillView>()
            .Connect();

        ViewBindings.Observe(viewModel, static vm => vm.State, Render);
    }

    private void Render(SubscriptionsViewState state)
    {
        if (IsRetired)
            return;

        var isAllSelected = state.SelectedChannel is null;
        if (_lastAllSelected != isAllSelected)
        {
            _lastAllSelected = isAllSelected;
            if (isAllSelected)
            {
                AllChannelButton.AddCssClass("active");
                AllChannelButton.AddCssClass("selected");
            }
            else
            {
                AllChannelButton.RemoveCssClass("active");
                AllChannelButton.RemoveCssClass("selected");
            }
        }

        Root.RevealChild = state.Channels.Count > 0;
        _channelModel?.SetItems(state.Channels);
    }

    private void OnAllButtonClicked()
    {
        viewModel.SelectChannelAsync(null, barActions.GetBatchSize()).FireAndForget(Logger);
    }

    private static string GetChannelKey(SubscribedChannel channel)
    {
        return !string.IsNullOrWhiteSpace(channel.Id) ? channel.Id : channel.Url;
    }
}