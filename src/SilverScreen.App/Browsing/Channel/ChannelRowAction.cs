using Adw;
using Gtk;

namespace SilverScreen.Browsing.Channel;

internal static class ChannelRowAction
{
    public static void Add(ActionRow row, string icon, string label, Action activate)
    {
        var button = Button.NewFromIconName(icon);
        button.TooltipText = label;
        button.Valign = Align.Center;
        button.AddCssClass("flat");
        button.AddCssClass("circular");
        button.OnClicked += (_, _) => activate();
        row.AddSuffix(button);
        row.Activatable = true;
        row.ActivatableWidget = button;
        row.Focusable = false;
    }
}
