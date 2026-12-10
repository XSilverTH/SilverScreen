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
        var leftClick = GestureClick.New();
        leftClick.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onLeftReleased = (_, _) =>
        {
            if (TryGetViewModel(out var channel))
                subscriptionsViewModel.SelectChannelAsync(channel, barActions.GetBatchSize()).FireAndForget(Logger);
        };
        leftClick.OnReleased += onLeftReleased;
        Root.AddController(leftClick);

        var rightClick = GestureClick.New();
        rightClick.Button = 3;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onRightPressed = (gesture, args) =>
        {
            if (!TryGetViewModel(out _))
                return;

            gesture.SetState(EventSequenceState.Claimed);
            ShowContextMenu(args.X, args.Y);
        };
        rightClick.OnPressed += onRightPressed;
        Root.AddController(rightClick);

        var keyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKeyPressed =
            (_, args) =>
            {
                if (!TryGetViewModel(out var channel))
                    return false;

                switch (args.Keyval)
                {
                    case Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space:
                        subscriptionsViewModel.SelectChannelAsync(channel, barActions.GetBatchSize())
                            .FireAndForget(Logger);
                        return true;
                    case Constants.KEY_Left when _itemContext?.Index == 0 && barActions.FocusAllButton is not null:
                        barActions.FocusAllButton();
                        return true;
                    default:
                        return false;
                }
            };
        keyController.OnKeyPressed += onKeyPressed;
        Root.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            leftClick.OnReleased -= onLeftReleased;
            Root.RemoveController(leftClick);

            rightClick.OnPressed -= onRightPressed;
            Root.RemoveController(rightClick);

            keyController.OnKeyPressed -= onKeyPressed;
            Root.RemoveController(keyController);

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

        AvatarStack.VisibleChildName = "placeholder";
        Bind(AvatarPicture, p => p.Paintable)
            .FromAsync(ct => LoadAvatarAsync(channel, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(_ =>
            {
                if (!IsRetired)
                    AvatarStack.VisibleChildName = AvatarPicture.Paintable is not null
                        ? "picture"
                        : "placeholder";
            });

        BindingLifetime.OnRetire(() =>
        {
            DetachContextMenu();
            AvatarStack.VisibleChildName = "placeholder";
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
        if (isSelected)
        {
            Root.AddCssClass("selected");
            Root.AddCssClass("active");
        }
        else
        {
            Root.RemoveCssClass("selected");
            Root.RemoveCssClass("active");
        }
    }

    private async Task<Paintable?> LoadAvatarAsync(SubscribedChannel channel, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(channel.AvatarUrl))
            return null;

        try
        {
            var result = await thumbnails.GetThumbnailAsync(channel.AvatarUrl, ct).ConfigureAwait(false);
            if (result is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(
                result.LocalPath, AvatarSize, AvatarSize, ct, AvatarSemaphore).ConfigureAwait(false);
            if (pixbuf is null)
                return null;

            return Texture.NewForPixbuf(pixbuf);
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