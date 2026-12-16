using Giral;
using Gtk;
using Serilog;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Channel;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelControlsBarView(ChannelViewModel viewModel)
    : View<Box, ChannelViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<ChannelControlsBarView>();
    private Func<int>? _getBatchSize;
    private bool _updatingSortDropdown;

    public void SetBatchSizeProvider(Func<int> getBatchSize)
    {
        _getBatchSize = getBatchSize;
    }

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.State, state =>
        {
            UpdateSort(state.Sort);
            UpdateSubscriptionButton(state);
        });
    }

    private void UpdateSubscriptionButton(ChannelViewState state)
    {
        var canShow = !string.IsNullOrWhiteSpace(state.Url) && (state.IsSuccess || !state.IsLoading);
        ChannelSubscribeButton.Visible = canShow;
        ChannelSubscribeButton.Sensitive =
            canShow && state is { IsLoading: false, IsSubscriptionBusy: false, IsSuccess: true };

        if (state.IsSubscriptionBusy)
        {
            ChannelSubscribeButton.Label = state.IsSubscribed ? "Unsubscribing…" : "Subscribing…";
            return;
        }

        if (state.IsSubscribed)
        {
            ChannelSubscribeButton.Label = "Subscribed";
            ChannelSubscribeButton.TooltipText = "Unsubscribe from channel";
            ChannelSubscribeButton.RemoveCssClass("suggested-action");
        }
        else
        {
            ChannelSubscribeButton.Label = "Subscribe";
            ChannelSubscribeButton.TooltipText = "Subscribe to channel";
            ChannelSubscribeButton.AddCssClass("suggested-action");
        }
    }

    private void UpdateSort(ChannelVideoSort sort)
    {
        _updatingSortDropdown = true;
        try
        {
            var sortIndex = sort switch
            {
                ChannelVideoSort.Oldest => 1u,
                ChannelVideoSort.Popular => 2u,
                _ => 0u
            };
            if (ChannelSortDropdown.Selected != sortIndex)
                ChannelSortDropdown.Selected = sortIndex;
        }
        finally
        {
            _updatingSortDropdown = false;
        }
    }

    private async Task OnSortDropdownSelected()
    {
        if (_updatingSortDropdown || IsRetired)
            return;

        try
        {
            var selected = ChannelSortDropdown.Selected;
            var count = _getBatchSize?.Invoke() ?? VideoFeedConstants.DefaultPageSize;
            await ViewModel.SetSortSelection(selected, count);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to update channel sort selection");
        }
    }

    private async Task OnSubscribeClicked(CancellationToken ct)
    {
        if (IsRetired)
            return;

        try
        {
            await ViewModel.ToggleSubscriptionAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to update channel subscription");
        }
    }
}