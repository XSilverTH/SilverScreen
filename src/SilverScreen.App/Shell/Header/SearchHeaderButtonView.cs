using Giral;
using Gtk;
using SilverScreen.Browsing.Search;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Search header button hosting a lazily-mounted <see cref="SearchPopoverView" />.
/// </summary>
[View(Composable = true)]
public sealed partial class SearchHeaderButtonView : View<MenuButton>
{
    public void Open()
    {
        Root.Popup();
    }

    private void OnClosed()
    {
        if (SearchPopoverHost.MountedView is SearchPopoverView popover)
            popover.OnClosed();
    }

    private void OnVisibleChanged()
    {
        if (!SearchPopover.GetVisible())
            return;

        if (SearchPopoverHost.MountedView is SearchPopoverView existing)
        {
            existing.OnOpened();
            return;
        }

        ViewAsync.Run(async ct =>
        {
            if (await SearchPopoverHost.LoadAsync(ct) is SearchPopoverView loaded)
                loaded.OnOpened();
        });
    }
}