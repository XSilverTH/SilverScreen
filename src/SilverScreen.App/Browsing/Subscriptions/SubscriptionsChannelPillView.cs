using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Browsing.Channel;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Subscriptions;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Subscriptions;

[View]
public sealed partial class SubscriptionsChannelPillView(
    SubscriptionsViewModel subscriptionsViewModel,
    SubscriptionsBarActions barActions,
    IThumbnailService thumbnails,
    INavigationService navigation)
    : View<Box, SubscribedChannel>
{
    private const int AvatarSize = 56;
    private static readonly ILogger Logger = Log.ForContext<SubscriptionsChannelPillView>();
    private static readonly SemaphoreSlim AvatarSemaphore = new(4, 4);
    private PopoverMenu? _contextMenu;

    private ItemContext? _itemContext;

    protected override void OnInitialized()
    {
        CardInputHelper.Attach(
            Root, Lifetime,
            () =>
            {
                if (TryGetViewModel(out var channel))
                    subscriptionsViewModel.SelectChannelAsync(channel, barActions.GetBatchSize()).FireAndForget(Logger);
            },
            onContextMenu: (x, y) =>
            {
                if (HasViewModel) ShowContextMenu(x, y);
            });

        var leftKey = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onLeftKey =
            (_, args) =>
            {
                if (args.Keyval == Constants.KEY_Left && _itemContext?.Index == 0 &&
                    barActions.FocusAllButton is not null)
                {
                    barActions.FocusAllButton();
                    return true;
                }

                return false;
            };
        leftKey.OnKeyPressed += onLeftKey;
        Root.AddController(leftKey);

        Lifetime.OnRetire(() =>
        {
            leftKey.OnKeyPressed -= onLeftKey;
            Root.RemoveController(leftKey);
            DetachContextMenu();
        });
    }

    protected override void OnItemInitialized(ItemContext itemContext)
    {
        _itemContext = itemContext;
    }

    protected override void OnViewModelBound()
    {
        var channel = ViewModel;
        NameLabel.SetText(channel.Title);
        Root.TooltipText = FormatChannelTooltip(channel);
        AvatarPicture.AlternativeText = $"{channel.Title} avatar";

        var itemActions = ItemActions("channel-item");
        itemActions.Add("open-channel", () =>
        {
            if (!string.IsNullOrWhiteSpace(channel.Url))
                navigation.NavigateToChannel(channel.Url, channel.Title);
        });

        Bindings.Observe(
            subscriptionsViewModel,
            static vm => vm.State,
            state => SetSelected(IsChannelSelected(channel, state.SelectedChannel)));

        MediaStackState.Reset(AvatarStack, !string.IsNullOrWhiteSpace(channel.AvatarUrl));
        Bind(AvatarPicture, p => p.Paintable)
            .FromAsync(ct => LoadAvatarAsync(channel, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                    MediaStackState.Apply(AvatarStack, state, AvatarPicture.Paintable is not null);
            });

        BindingLifetime.OnRetire(() =>
        {
            DetachContextMenu();
            AvatarPicture.SetPaintable(null);
            AvatarStack.VisibleChildName = MediaStackState.Loading;
            SetSelected(false);
            NameLabel.SetText(string.Empty);
            Root.TooltipText = string.Empty;
        });
    }

    private void ShowContextMenu(double x, double y)
    {
        DetachContextMenu();

        if (!TryGetViewModel(out var channel) || string.IsNullOrWhiteSpace(channel.Url))
            return;

        var menu = NativeMenu.Create(Commands)
            .Item("Open channel", "channel-item.open-channel")
            .Menu;

        var popover = PopoverMenu.NewFromModel(menu);
        popover.SetParent(Root);
        popover.HasArrow = false;
        popover.Halign = Align.Start;
        popover.SetPointingTo(new Rectangle { X = (int)x, Y = (int)y, Width = 1, Height = 1 });
        _contextMenu = popover;
        popover.Popup();
    }

    private void DetachContextMenu()
    {
        if (_contextMenu is not { } popover)
            return;

        _contextMenu = null;
        if (popover.Visible)
            popover.Popdown();
        if (popover.GetParent() is not null)
            popover.Unparent();
    }

    private void SetSelected(bool isSelected)
    {
        Root.SetCssClass("selected", isSelected);
        Root.SetCssClass("active", isSelected);
    }

    private async Task<Paintable?> LoadAvatarAsync(SubscribedChannel channel, CancellationToken ct)
    {
        try
        {
            return await ImagePixbufLoader.LoadTextureAsync(
                thumbnails, channel.AvatarUrl, AvatarSize, AvatarSize, ct, AvatarSemaphore).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load channel avatar for {Title}", channel.Title);
            return null;
        }
    }

    private static bool IsChannelSelected(SubscribedChannel channel, SubscribedChannel? selected)
    {
        return selected is not null && (selected.Id == channel.Id || selected.Url == channel.Url);
    }

    private static string FormatChannelTooltip(SubscribedChannel ch)
    {
        return ChannelFormatter.ExtractHandle(ch.Url) is { Length: > 0 } h &&
               !string.Equals(ch.Title, h, StringComparison.OrdinalIgnoreCase)
            ? $"{ch.Title} ({h})"
            : ch.Title;
    }
}