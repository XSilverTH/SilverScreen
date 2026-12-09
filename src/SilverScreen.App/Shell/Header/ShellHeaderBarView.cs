using Adw;
using Giral;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Declaratively composed shell <see cref="Adw.HeaderBar" /> hosting all header controls
///     as Giral composable views.
/// </summary>
[View(Composable = true)]
public sealed partial class ShellHeaderBarView : View<Adw.HeaderBar>
{
    public ViewSwitcher ViewSwitcher => HeaderViewSwitcher;

    public QueueHeaderButtonView? QueueButton => QueueButtonHost.MountedView as QueueHeaderButtonView;

    /// <summary>Controls visibility of the title view switcher during responsive breakpoint shifts.</summary>
    public void SetTitleWidgetRevealed(bool revealed)
    {
        Root.TitleWidget = revealed ? HeaderViewSwitcher : null;
    }

    public void OpenSearch()
    {
        if (SearchButtonHost.MountedView is SearchHeaderButtonView search)
            search.Open();
    }
}
