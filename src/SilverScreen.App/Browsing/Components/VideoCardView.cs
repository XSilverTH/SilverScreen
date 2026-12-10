using Adw;
using Gdk;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Domain;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Components;

[View]
public sealed partial class VideoCardView(VideoCardServices services)
    : View<Bin, VideoSummary>
{
    private VideoCardContextMenu? _contextMenu;

    protected override void OnInitialized()
    {
        _contextMenu = new VideoCardContextMenu(
            Context,
            services.Navigation,
            services.Playback,
            services.Queue,
            services.Notifications,
            Clipboard,
            services.Downloads,
            services.Preferences);

        if (MetadataHost.MountedView is VideoCardMetadataView metadata)
        {
            _contextMenu.AttachTo(Card, metadata.MenuButton);
            metadata.ContextMenuRequested += OnContextMenuRequested;
            Lifetime.OnRetire(() => metadata.ContextMenuRequested -= OnContextMenuRequested);
        }

        var click = GestureClick.New();
        click.Button = 0;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onReleased = OnCardReleased;
        click.OnReleased += onReleased;
        Card.AddController(click);

        var rightClick = GestureClick.New();
        rightClick.Button = 3;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onRightClick = OnCardRightClicked;
        rightClick.OnPressed += onRightClick;
        Card.AddController(rightClick);

        var keyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey = OnKeyPressed;
        keyController.OnKeyPressed += onKey;
        Card.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            click.OnReleased -= onReleased;
            Card.RemoveController(click);
            rightClick.OnPressed -= onRightClick;
            Card.RemoveController(rightClick);
            keyController.OnKeyPressed -= onKey;
            Card.RemoveController(keyController);
            _contextMenu.Dispose();
            _contextMenu = null;
        });
    }

    protected override void OnViewModelBound()
    {
        var video = ViewModel;
        _contextMenu?.Dismiss();
        _contextMenu?.SetVideo(video);
        Card.TooltipText = VideoCardFormatting.FormatCardTooltip(video);

        Bind(ThumbnailHost).From(vm => vm);
        Bind(MetadataHost).From(vm => vm);

        BindingLifetime.OnRetire(() =>
        {
            _contextMenu?.Dismiss();
            _contextMenu?.SetVideo(null);
            Card.TooltipText = string.Empty;
        });
    }

    private void OnContextMenuRequested()
    {
        _contextMenu?.ShowAt();
    }

    private void OnCardReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (!TryGetViewModel(out var video))
            return;

        if (sender.GetCurrentButton() == 1) _contextMenu?.Play(video);
        else if (sender.GetCurrentButton() == 2) _contextMenu?.AddToQueue(video);
    }

    private void OnCardRightClicked(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        if (!HasViewModel)
            return;
        sender.SetState(EventSequenceState.Claimed);
        _contextMenu?.ShowAt((int)args.X, (int)args.Y);
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || !TryGetViewModel(out var video))
            return false;

        switch (args.Keyval)
        {
            case Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space:
                _contextMenu?.Play(video);
                return true;
            case Constants.KEY_Menu:
            case Constants.KEY_F10 when (args.State & ModifierType.ShiftMask) != 0:
                _contextMenu?.ShowAt();
                return true;
            case Constants.KEY_c or Constants.KEY_C:
                _contextMenu?.OpenChannel(video);
                return true;
            default:
                return false;
        }
    }
}