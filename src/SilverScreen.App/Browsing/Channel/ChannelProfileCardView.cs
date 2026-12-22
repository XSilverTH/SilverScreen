using Gdk;
using Giral;
using Giral.Adwaita;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelProfileCardView(
    ChannelViewModel viewModel,
    IThumbnailService thumbnails,
    INotificationService? notifications = null)
    : View<Box, ChannelViewModel>(viewModel)
{
    private const int AvatarSize = 64;
    private const int BannerDecodeWidth = 1280;
    private const int BannerDecodeHeight = 220;
    private static readonly ILogger Logger = Log.ForContext<ChannelProfileCardView>();
    private AsyncOperationSnapshot _bannerLoadState;
    private string? _bannerStateUrl;

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.State, Render);

        Bind(ChannelAvatarPicture, p => p.Paintable)
            .FromAsync(static vm => vm.AvatarUrl, LoadAvatarAsync)
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                    MediaStackState.Apply(ChannelAvatarStack, state, ChannelAvatarPicture.Paintable is not null);
            });

        Bind(ChannelBannerPicture, p => p.Paintable)
            .FromAsync(static vm => vm.BannerUrl, LoadBannerAsync)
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

    private void Render(ChannelViewState state)
    {
        ChannelName.SetText(state.Name);

        var handle = !string.IsNullOrWhiteSpace(state.Handle)
            ? state.Handle
            : ChannelFormatter.ExtractHandle(state.Url);
        var hasHandle = !string.IsNullOrWhiteSpace(handle);
        ChannelHandle.Visible = hasHandle;
        if (hasHandle)
            ChannelHandle.SetText(handle!);

        ChannelSubscribers.Visible = state.SubscriberCount is not null;
        if (state.SubscriberCount is { } subs)
            ChannelSubscribers.SetText(ChannelFormatter.FormatSubscribers(subs));

        ChannelMetaDot1.Visible = ChannelHandle.Visible && ChannelSubscribers.Visible;

        var oneLineBio = ChannelFormatter.FormatOneLineBio(state.Description);
        var hasBio = !string.IsNullOrWhiteSpace(oneLineBio);
        ChannelBioButton.Visible = hasBio;
        if (hasBio)
            ChannelBioPreview.SetText(oneLineBio!);

        UpdateSubscriptionButton(state);

        MenuCopyLinkButton.Sensitive = !string.IsNullOrWhiteSpace(state.Url);
        MenuCopyRssButton.Sensitive = !string.IsNullOrWhiteSpace(state.ChannelId);
        MenuQueueLatestButton.Sensitive = state.Videos.Count > 0;

        UpdateBannerState(state);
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

    private void UpdateSubscriptionButton(ChannelViewState state)
    {
        var canShow = !string.IsNullOrWhiteSpace(state.Url) && (state.IsSuccess || !state.IsLoading);
        ChannelSubscribeButton.Visible = canShow;
        ChannelSubscribeButton.Sensitive =
            canShow && state is { IsLoading: false, IsSuccess: true };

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
        if (IsRetired)
            return;

        ChannelMorePopover.Popdown();
        var url = ViewModel.State.Url;
        if (string.IsNullOrWhiteSpace(url))
            return;

        Clipboard.SetText(url);
        notifications?.ShowToast("Channel link copied");
    }

    private void OnCopyRssClicked()
    {
        if (IsRetired)
            return;

        ChannelMorePopover.Popdown();
        var rssUrl = ChannelFormatter.GetRssFeedUrl(ViewModel.State.ChannelId);
        if (string.IsNullOrWhiteSpace(rssUrl))
            return;

        Clipboard.SetText(rssUrl);
        notifications?.ShowToast("RSS feed URL copied");
    }

    private async Task<Paintable?> LoadAvatarAsync(string? avatarUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(avatarUrl))
            return null;

        try
        {
            var result = await thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (result is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(result.LocalPath, AvatarSize, AvatarSize, ct)
                .ConfigureAwait(false);
            return pixbuf is null ? null : Texture.NewForPixbuf(pixbuf);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load channel avatar");
            return null;
        }
    }

    private async Task<Paintable?> LoadBannerAsync(string? bannerUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(bannerUrl))
            return null;

        try
        {
            var result = await thumbnails.GetThumbnailAsync(bannerUrl, ct).ConfigureAwait(false);
            if (result is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(
                    result.LocalPath, BannerDecodeWidth, BannerDecodeHeight, ct)
                .ConfigureAwait(false);
            return pixbuf is null ? null : Texture.NewForPixbuf(pixbuf);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load channel banner");
            return null;
        }
    }
}