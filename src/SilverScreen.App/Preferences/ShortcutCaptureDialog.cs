using Gdk;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Constants = Gdk.Constants;
using Dialog = Adw.Dialog;
using Functions = Gdk.Functions;

namespace SilverScreen.Preferences;

public sealed record ShortcutCaptureRequest(CommandDefinition Command);

[View]
public sealed partial class ShortcutCaptureDialog(
    ShortcutCaptureRequest request,
    DialogTicket ticket)
    : View<Dialog>
{
    protected override void OnInitialized()
    {
        var cmd = request.Command;
        CommandTitleLabel.SetText(cmd.Title ?? cmd.Id);

        var current = cmd.DisplayAccelerators;
        if (!string.IsNullOrWhiteSpace(current))
        {
            CurrentShortcutLabel.Accelerator = current;
            CurrentShortcutLabel.Visible = true;
            CurrentDisabledLabel.Visible = false;
            DisableButton.Sensitive = true;
        }
        else
        {
            CurrentShortcutLabel.Visible = false;
            CurrentDisabledLabel.Visible = true;
            DisableButton.Sensitive = false;
        }

        var keyController = EventControllerKey.New();
        keyController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKeyPressed =
            OnKeyPressed;
        keyController.OnKeyPressed += onKeyPressed;
        Root.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            keyController.OnKeyPressed -= onKeyPressed;
            Root.RemoveController(keyController);
        });
    }

    private void OnCancelClicked()
    {
        ticket.Close();
    }

    private void OnDisableClicked()
    {
        Commands?.ClearShortcut(request.Command.Id);
        ticket.Close();
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (Commands is not { } registry)
            return false;

        if (IsModifierOnlyKeyval(args.Keyval))
            return true;

        var defaultModMask = Gtk.Functions.AcceleratorGetDefaultModMask();
        var mods = args.State & defaultModMask;

        if (mods == 0)
        {
            switch (args.Keyval)
            {
                case Constants.KEY_Escape:
                    ticket.Close();
                    return true;
                case Constants.KEY_BackSpace:
                    registry.ClearShortcut(request.Command.Id);
                    ticket.Close();
                    return true;
            }
        }

        var trigger = FormatCapturedTrigger(args.Keyval, args.State);
        if (string.IsNullOrWhiteSpace(trigger))
            return true;

        var result = registry.TrySetShortcut(request.Command.Id, trigger);
        if (result.Succeeded)
        {
            ticket.Close();
            return true;
        }

        var conflictNames = result.Conflicts
            .Select(static c => c.ConflictingCommand.Title ?? c.ConflictingCommand.Id)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var message = conflictNames.Length > 0
            ? $"Already assigned to {string.Join(", ", conflictNames)}."
            : result.ErrorMessage ?? "Could not assign this shortcut.";

        ConflictLabel.SetText(message);
        ConflictLabel.Visible = true;
        return true;
    }

    private static bool IsModifierOnlyKeyval(uint keyval)
    {
        return keyval is
            Constants.KEY_Shift_L or Constants.KEY_Shift_R or
            Constants.KEY_Control_L or Constants.KEY_Control_R or
            Constants.KEY_Alt_L or Constants.KEY_Alt_R or
            Constants.KEY_Meta_L or Constants.KEY_Meta_R or
            Constants.KEY_Super_L or Constants.KEY_Super_R or
            Constants.KEY_Hyper_L or Constants.KEY_Hyper_R or
            Constants.KEY_ISO_Level3_Shift or Constants.KEY_ISO_Level5_Shift or
            Constants.KEY_Caps_Lock or Constants.KEY_Num_Lock or Constants.KEY_Scroll_Lock;
    }

    private static string? FormatCapturedTrigger(uint keyval, ModifierType state)
    {
        var defaultModMask = Gtk.Functions.AcceleratorGetDefaultModMask();
        var mods = state & defaultModMask;

        if (mods == ModifierType.ShiftMask && !IsAsciiLetter(keyval))
            mods = 0;
        else if ((mods & ModifierType.ShiftMask) == 0)
            keyval = Functions.KeyvalToLower(keyval);

        var accel = Gtk.Functions.AcceleratorName(keyval, mods);
        if (!string.IsNullOrWhiteSpace(accel))
            return accel;

        var lowered = Functions.KeyvalToLower(keyval);
        return lowered == 0 ? null : Functions.KeyvalName(lowered);
    }

    private static bool IsAsciiLetter(uint keyval)
    {
        return keyval is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    }
}