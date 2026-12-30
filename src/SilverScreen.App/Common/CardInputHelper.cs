using Gdk;
using Giral;
using GObject;
using Gtk;
using Action = System.Action;
using Constants = Gdk.Constants;

namespace SilverScreen.Common;

/// <summary>Shared click, context-menu, and keyboard activation wiring for card and row widgets.</summary>
internal static class CardInputHelper
{
    public static void Attach(
        Widget target,
        LifetimeScope lifetime,
        Action? onActivate = null,
        Action? onMiddleClick = null,
        Action<int, int>? onContextMenu = null,
        Action? onKeyboardContextMenu = null)
    {
        if (onActivate is not null || onMiddleClick is not null)
        {
            var click = GestureClick.New();
            click.SetButton(0);
            SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onReleased = (_, _) =>
            {
                var btn = click.GetCurrentButton();
                switch (btn)
                {
                    case 1:
                        onActivate?.Invoke();
                        break;
                    case 2:
                        onMiddleClick?.Invoke();
                        break;
                }
            };
            click.OnReleased += onReleased;
            target.AddController(click);
            lifetime.OnRetire(() =>
            {
                click.OnReleased -= onReleased;
                target.RemoveController(click);
            });
        }

        if (onContextMenu is not null)
        {
            var rightClick = GestureClick.New();
            rightClick.SetButton(3);
            SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onPressed = (_, args) =>
            {
                rightClick.SetState(EventSequenceState.Claimed);
                onContextMenu((int)Math.Round(args.X), (int)Math.Round(args.Y));
            };
            rightClick.OnPressed += onPressed;
            target.AddController(rightClick);
            lifetime.OnRetire(() =>
            {
                rightClick.OnPressed -= onPressed;
                target.RemoveController(rightClick);
            });
        }

        if (onActivate is null && onKeyboardContextMenu is null)
            return;

        var key = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey =
            (_, args) =>
            {
                if (onActivate is not null &&
                    args.Keyval is Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space)
                {
                    onActivate();
                    return true;
                }

                if (onKeyboardContextMenu is not null &&
                    (args.Keyval == Constants.KEY_Menu ||
                     (args.Keyval == Constants.KEY_F10 && args.State.HasFlag(ModifierType.ShiftMask))))
                {
                    onKeyboardContextMenu();
                    return true;
                }

                return false;
            };
        key.OnKeyPressed += onKey;
        target.AddController(key);
        lifetime.OnRetire(() =>
        {
            key.OnKeyPressed -= onKey;
            target.RemoveController(key);
        });
    }
}