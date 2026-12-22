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
    private bool _updatingControls;

    public void SetBatchSizeProvider(Func<int> getBatchSize)
    {
        _getBatchSize = getBatchSize;
    }

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.State, Render);
    }

    private void Render(ChannelViewState state)
    {
        _updatingControls = true;
        try
        {
            var sortIndex = state.Sort switch
            {
                ChannelVideoSort.Oldest => 1u,
                ChannelVideoSort.Popular => 2u,
                _ => 0u
            };
            if (ChannelSortDropdown.Selected != sortIndex)
                ChannelSortDropdown.Selected = sortIndex;

            SyncSectionButtons(state.ActiveSection);
            VideoControlsBox.Visible = state.ActiveSection == ChannelSection.Videos;
            OfflineChipButton.Visible = state.OfflineOnly;
            if (FilterOfflineCheck.Active != state.OfflineOnly)
                FilterOfflineCheck.Active = state.OfflineOnly;
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void SyncSectionButtons(ChannelSection active)
    {
        var target = active switch
        {
            ChannelSection.Playlists => SectionPlaylistsButton,
            ChannelSection.Live => SectionLiveButton,
            ChannelSection.Posts => SectionPostsButton,
            ChannelSection.Channels => SectionChannelsButton,
            _ => SectionVideosButton
        };

        if (!target.Active)
            target.Active = true;
    }

    private void OnSectionVideosToggled()
    {
        if (!_updatingControls && SectionVideosButton.Active)
            ViewModel.SetActiveSection(ChannelSection.Videos);
    }

    private void OnSectionPlaylistsToggled()
    {
        if (!_updatingControls && SectionPlaylistsButton.Active)
            ViewModel.SetActiveSection(ChannelSection.Playlists);
    }

    private void OnSectionLiveToggled()
    {
        if (!_updatingControls && SectionLiveButton.Active)
            ViewModel.SetActiveSection(ChannelSection.Live);
    }

    private void OnSectionPostsToggled()
    {
        if (!_updatingControls && SectionPostsButton.Active)
            ViewModel.SetActiveSection(ChannelSection.Posts);
    }

    private void OnSectionChannelsToggled()
    {
        if (!_updatingControls && SectionChannelsButton.Active)
            ViewModel.SetActiveSection(ChannelSection.Channels);
    }

    private void OnFilterOfflineToggled()
    {
        if (_updatingControls || IsRetired)
            return;

        ViewModel.SetOfflineOnly(FilterOfflineCheck.Active);
    }

    private void OnClearOfflineFilterClicked()
    {
        if (IsRetired)
            return;

        ViewModel.SetOfflineOnly(false);
    }

    private async Task OnSortDropdownSelected()
    {
        if (_updatingControls || IsRetired)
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
}
