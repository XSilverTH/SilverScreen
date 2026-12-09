using Giral;
using Gtk;

namespace SilverScreen.Shell.Navigation;

/// <summary>
///     Shell header back button declaratively bound to <see cref="ShellNavigator" />
///     and wired to the unified <c>win.go-back</c> action.
/// </summary>
[View(Composable = true)]
public sealed partial class NavigationBackButtonView(ShellNavigator navigator)
    : View<Button>
{
    protected override void OnInitialized()
    {
        var target = Root.GetParent() is ViewHost host ? (Widget)host : Root;
        ViewBindings.Bind(target, w => w.Visible)
            .From(navigator, n => n.ShowShellBackButton);
        ViewBindings.Bind(Root, b => b.Visible)
            .From(navigator, n => n.ShowShellBackButton);
        ViewBindings.Bind(Root, b => b.TooltipText)
            .From(navigator, n => n.BackTooltipText);
    }
}
