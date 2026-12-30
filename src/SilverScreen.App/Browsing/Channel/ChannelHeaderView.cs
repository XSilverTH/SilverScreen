using Gdk;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Common;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelHeaderView(
    ChannelViewModel viewModel,
    IThumbnailService thumbnails,
    INotificationService? notifications = null)
    : View<Revealer, ChannelViewModel>(viewModel)
{
    private const int AvatarSize = 64, BannerDecodeWidth = 1280, BannerDecodeHeight = 220;
    private const double CollapseThreshold = 50.0, TopRevealThreshold = 1.0, TopHoverZoneThreshold = 40.0;
    private const long LayoutStabilizationMs = 350;
    private static readonly ILogger Logger = Log.ForContext<ChannelHeaderView>();

    private readonly Dictionary<ChannelSection, Adjustment> _adjustments = [];
    private Adjustment? _activeVadjustment;
    private AsyncOperationSnapshot _bannerLoadState;
    private string? _bannerStateUrl;
    private Func<int>? _getBatchSize;
    private bool _isHeaderCollapsed, _isUserScrollingUp, _updatingControls;
    private long _lastHeaderStateChangeTicks, _lastScrollDownTicks, _lastUserScrollTicks;
    private double _lastScrollY;

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.State, Render);

        Bind(ChannelAvatarPicture, p => p.Paintable)
            .FromAsync(static vm => vm.AvatarUrl,
                (url, ct) => LoadImageAsync(url, AvatarSize, AvatarSize, "channel avatar", ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                    MediaStackState.Apply(ChannelAvatarStack, state, ChannelAvatarPicture.Paintable is not null);
            });

        Bind(ChannelBannerPicture, p => p.Paintable)
            .FromAsync(static vm => vm.BannerUrl,
                (url, ct) => LoadImageAsync(url, BannerDecodeWidth, BannerDecodeHeight, "channel banner", ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (IsRetired)
                    return;

                _bannerLoadState = state;
                _bannerStateUrl = ViewModel.BannerUrl;
                UpdateBannerState(ViewModel.State);
            });

        BindingLifetime.OnRetire(() =>
        {
            _bannerLoadState = default;
            _bannerStateUrl = null;
            ChannelAvatarPicture.SetPaintable(null);
            ChannelBannerPicture.SetPaintable(null);
            ChannelBannerStack.VisibleChildName = MediaStackState.Loading;
            ChannelBannerContainer.Visible = false;
        });
    }

    public void AttachVideoList(VideoListView videoList)
    {
        ArgumentNullException.ThrowIfNull(videoList);
        _getBatchSize = videoList.GetBatchSize;
        AttachSectionScroller(ChannelSection.Videos, videoList.ScrolledWindow);
    }

    internal void AttachSectionScroller(ChannelSection section, ScrolledWindow scrolledWindow)
    {
        var adjustment = scrolledWindow.Vadjustment;
        if (adjustment is not null)
            _adjustments[section] = adjustment;
        AttachScrollTracking(scrolledWindow, adjustment);
    }

    public void SetActiveSection(ChannelSection section)
    {
        _activeVadjustment = _adjustments.GetValueOrDefault(section);
        SetHeaderCollapsed(false);
    }

    public void SetHeaderCollapsed(bool collapsed)
    {
        if (IsRetired)
            return;

        _isHeaderCollapsed = collapsed;
        Root.RevealChild = !collapsed;
        _lastHeaderStateChangeTicks = Environment.TickCount64;
        if (_activeVadjustment is not null)
            _lastScrollY = _activeVadjustment.Value;
    }

    private void Render(ChannelViewState state)
    {
        ChannelName.SetText(state.Name);

        var handle = !string.IsNullOrWhiteSpace(state.Handle)
            ? state.Handle
            : ChannelFormatter.ExtractHandle(state.Url);
        ChannelHandle.Visible = !string.IsNullOrWhiteSpace(handle);
        if (ChannelHandle.Visible)
            ChannelHandle.SetText(handle!);

        ChannelSubscribers.Visible = state.SubscriberCount is not null;
        if (state.SubscriberCount is { } subs)
            ChannelSubscribers.SetText(ChannelFormatter.FormatSubscribers(subs));
        ChannelMetaDot1.Visible = ChannelHandle.Visible && ChannelSubscribers.Visible;

        var oneLineBio = ChannelFormatter.FormatOneLineBio(state.Description);
        ChannelBioButton.Visible = !string.IsNullOrWhiteSpace(oneLineBio);
        if (ChannelBioButton.Visible)
            ChannelBioPreview.SetText(oneLineBio!);

        var canSubscribe = !string.IsNullOrWhiteSpace(state.Url) && (state.IsSuccess || !state.IsLoading);
        ChannelSubscribeButton.Visible = canSubscribe;
        ChannelSubscribeButton.Sensitive = canSubscribe && state is { IsLoading: false, IsSuccess: true };
        ChannelSubscribeButton.Label = state.IsSubscribed ? "Subscribed" : "Subscribe";
        ChannelSubscribeButton.TooltipText = state.IsSubscribed ? "Unsubscribe from channel" : "Subscribe to channel";
        ChannelSubscribeButton.SetCssClass("suggested-action", !state.IsSubscribed);

        MenuCopyLinkButton.Sensitive = !string.IsNullOrWhiteSpace(state.Url);
        MenuCopyRssButton.Sensitive = !string.IsNullOrWhiteSpace(state.ChannelId);
        MenuQueueLatestButton.Sensitive = state.Videos.Count > 0;
        UpdateBannerState(state);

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

            var target = state.ActiveSection switch
            {
                ChannelSection.Playlists => SectionPlaylistsButton,
                ChannelSection.Live => SectionLiveButton,
                ChannelSection.Posts => SectionPostsButton,
                ChannelSection.Channels => SectionChannelsButton,
                _ => SectionVideosButton
            };
            if (!target.Active)
                target.Active = true;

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

    private void UpdateBannerState(ChannelViewState state)
    {
        if (state.IsLoading && string.IsNullOrWhiteSpace(state.ChannelId))
        {
            ChannelBannerStack.VisibleChildName = MediaStackState.Loading;
            ChannelBannerContainer.Visible = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(state.BannerUrl))
        {
            ChannelBannerContainer.Visible = false;
            return;
        }

        if (!string.Equals(_bannerStateUrl, state.BannerUrl, StringComparison.Ordinal) || _bannerLoadState.IsRunning)
        {
            ChannelBannerStack.VisibleChildName = MediaStackState.Loading;
            ChannelBannerContainer.Visible = true;
            return;
        }

        if (_bannerLoadState.IsSucceeded && ChannelBannerPicture.Paintable is not null)
        {
            ChannelBannerStack.VisibleChildName = MediaStackState.Picture;
            ChannelBannerContainer.Visible = true;
            return;
        }

        ChannelBannerContainer.Visible = false;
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

    private void OnAboutClicked()
    {
        if (IsRetired)
            return;
        ChannelMorePopover.Popdown();
        var snapshot = ViewModel.State;
        Root.PresentDialog<ChannelAboutDialog>(Context, dialog => dialog.BindState(snapshot));
    }

    private void OnQueueLatestClicked()
    {
        if (IsRetired)
            return;
        ChannelMorePopover.Popdown();
        ViewModel.QueueLatestUploads();
    }

    private void OnCopyLinkClicked()
    {
        CopyFromMenu(ViewModel.State.Url, "Channel link copied");
    }

    private void OnCopyRssClicked()
    {
        CopyFromMenu(ChannelFormatter.GetRssFeedUrl(ViewModel.State.ChannelId), "RSS feed URL copied");
    }

    private void CopyFromMenu(string? text, string toast)
    {
        if (IsRetired)
            return;
        ChannelMorePopover.Popdown();
        if (string.IsNullOrWhiteSpace(text))
            return;
        Clipboard.SetText(text);
        notifications?.ShowToast(toast);
    }

    private void OnSectionVideosToggled()
    {
        SelectSection(SectionVideosButton, ChannelSection.Videos);
    }

    private void OnSectionPlaylistsToggled()
    {
        SelectSection(SectionPlaylistsButton, ChannelSection.Playlists);
    }

    private void OnSectionLiveToggled()
    {
        SelectSection(SectionLiveButton, ChannelSection.Live);
    }

    private void OnSectionPostsToggled()
    {
        SelectSection(SectionPostsButton, ChannelSection.Posts);
    }

    private void OnSectionChannelsToggled()
    {
        SelectSection(SectionChannelsButton, ChannelSection.Channels);
    }

    private void SelectSection(ToggleButton button, ChannelSection section)
    {
        if (!_updatingControls && button.Active)
            ViewModel.SetActiveSection(section);
    }

    private void OnFilterOfflineToggled()
    {
        if (!_updatingControls && !IsRetired)
            ViewModel.SetOfflineOnly(FilterOfflineCheck.Active);
    }

    private void OnClearOfflineFilterClicked()
    {
        if (!IsRetired)
            ViewModel.SetOfflineOnly(false);
    }

    private async Task OnSortDropdownSelected()
    {
        if (_updatingControls || IsRetired)
            return;

        try
        {
            var count = _getBatchSize?.Invoke() ?? VideoFeedConstants.DefaultPageSize;
            await ViewModel.SetSortSelection(ChannelSortDropdown.Selected, count);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to update channel sort selection");
        }
    }

    private async Task<Paintable?> LoadImageAsync(
        string? url, int width, int height, string label, CancellationToken ct)
    {
        try
        {
            return await ImagePixbufLoader.LoadTextureAsync(thumbnails, url, width, height, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load {Label}", label);
            return null;
        }
    }

    private void AttachScrollTracking(ScrolledWindow scrolledWindow, Adjustment? vadjustment)
    {
        if (vadjustment is not null)
        {
            SignalHandler<Adjustment> onChanged = OnScrollValueChanged;
            vadjustment.OnValueChanged += onChanged;
            Lifetime.OnRetire(() => vadjustment.OnValueChanged -= onChanged);
        }

        var scrollController = EventControllerScroll.New(EventControllerScrollFlags.Vertical);
        scrollController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerScroll, EventControllerScroll.ScrollSignalArgs, bool> onScroll =
            OnScrollEvent;
        scrollController.OnScroll += onScroll;
        scrolledWindow.AddController(scrollController);

        var motionController = EventControllerMotion.New();
        motionController.SetPropagationPhase(PropagationPhase.Capture);
        SignalHandler<EventControllerMotion, EventControllerMotion.EnterSignalArgs> enterHandler =
            (_, e) => CheckHoverReveal(e.Y);
        SignalHandler<EventControllerMotion, EventControllerMotion.MotionSignalArgs> motionHandler =
            (_, e) => CheckHoverReveal(e.Y);
        motionController.OnEnter += enterHandler;
        motionController.OnMotion += motionHandler;
        scrolledWindow.AddController(motionController);

        Lifetime.OnRetire(() =>
        {
            scrollController.OnScroll -= onScroll;
            scrolledWindow.RemoveController(scrollController);
            motionController.OnEnter -= enterHandler;
            motionController.OnMotion -= motionHandler;
            scrolledWindow.RemoveController(motionController);
        });
    }

    private bool OnScrollEvent(EventControllerScroll sender, EventControllerScroll.ScrollSignalArgs args)
    {
        if (IsRetired)
            return false;

        switch (args.Dy)
        {
            case < -0.01:
                _isUserScrollingUp = true;
                _lastUserScrollTicks = Environment.TickCount64;
                break;
            case > 0.01:
                _isUserScrollingUp = false;
                _lastUserScrollTicks = _lastScrollDownTicks = Environment.TickCount64;
                break;
        }

        return false;
    }

    private void OnScrollValueChanged(object? sender, EventArgs args)
    {
        if (IsRetired || _activeVadjustment is null || !ReferenceEquals(sender, _activeVadjustment))
            return;

        var currentY = _activeVadjustment.Value;
        var now = Environment.TickCount64;
        if (now - _lastHeaderStateChangeTicks < LayoutStabilizationMs)
        {
            _lastScrollY = currentY;
            return;
        }

        if (!_isHeaderCollapsed)
        {
            if (currentY > CollapseThreshold && currentY > _lastScrollY)
                SetHeaderCollapsed(true);
        }
        else if (currentY <= TopRevealThreshold &&
                 (currentY < _lastScrollY || (_isUserScrollingUp && now - _lastUserScrollTicks < 500)))
        {
            SetHeaderCollapsed(false);
        }

        _lastScrollY = currentY;
    }

    private void CheckHoverReveal(double y)
    {
        if (IsRetired || !_isHeaderCollapsed)
            return;

        var now = Environment.TickCount64;
        if (now - _lastHeaderStateChangeTicks >= LayoutStabilizationMs &&
            now - _lastScrollDownTicks >= 300 &&
            y is >= 0 and <= TopHoverZoneThreshold)
            SetHeaderCollapsed(false);
    }
}