using Giral;
using Gtk;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Runtime dependency warning button and popover using Giral's <see cref="ScopedOperation{TResult}" />
///     for stale-safe off-thread diagnostics.
/// </summary>
[View(Composable = true)]
public sealed partial class DependencyWarningButtonView(
    RuntimeDependencyDiagnostics diagnostics,
    ISessionService? sessionService = null)
    : View<MenuButton>
{
    private static readonly ILogger Logger = Log.ForContext<DependencyWarningButtonView>();
    private ScopedOperation<IReadOnlyList<string>>? _refreshOp;
    private string? _loggedWarningsKey;
    private bool _popoverBuilt;
    private IReadOnlyList<string> _warnings = [];

    protected override void OnInitialized()
    {
        SetButtonVisible(false);

        _refreshOp = ViewAsync.LatestWins(
            ct => Task.Run(() => diagnostics.GetStartupWarnings(), ct),
            publish: ApplyWarnings);

        if (sessionService is not null)
        {
            sessionService.SessionChanged += OnSessionChanged;
            Lifetime.OnRetire(() => sessionService.SessionChanged -= OnSessionChanged);
        }

        ViewAsync.Idle(() => _refreshOp.Trigger());
    }

    private void OnSessionChanged(object? sender, EventArgs e) =>
        ViewAsync.Post(() => _refreshOp?.Trigger());

    private void ApplyWarnings(IReadOnlyList<string> warnings)
    {
        if (_warnings.SequenceEqual(warnings, StringComparer.Ordinal))
            return;

        _warnings = warnings;
        _popoverBuilt = false;

        if (warnings.Count == 0)
        {
            _loggedWarningsKey = null;
            DepsPopover.Child = null!;
            SetButtonVisible(false);
            return;
        }

        var joined = string.Join(" ", warnings);
        if (!string.Equals(_loggedWarningsKey, joined, StringComparison.Ordinal))
        {
            _loggedWarningsKey = joined;
            Logger.Warning("Runtime setup needed: {Warnings}", joined);
        }

        SetButtonVisible(true);
        if (DepsPopover.GetVisible())
            EnsurePopoverContent();
    }

    private void OnPopoverVisibleChanged()
    {
        if (DepsPopover.GetVisible())
            EnsurePopoverContent();
    }

    private void EnsurePopoverContent()
    {
        if (_popoverBuilt || _warnings.Count == 0)
            return;

        var popoverContent = Box.New(Orientation.Vertical, 12);
        popoverContent.MarginTop =
            popoverContent.MarginBottom = popoverContent.MarginStart = popoverContent.MarginEnd = 16;

        var heading = Label.New("Runtime setup needed");
        heading.AddCssClass("heading");
        heading.Xalign = 0;
        popoverContent.Append(heading);

        foreach (var warning in _warnings)
        {
            var warningLabel = Label.New(warning);
            warningLabel.Wrap = true;
            warningLabel.MaxWidthChars = 48;
            warningLabel.Xalign = 0;
            popoverContent.Append(warningLabel);
        }

        var preferencesButton = Button.NewWithLabel("Open Preferences");
        preferencesButton.ActionName = "win.preferences";
        preferencesButton.OnClicked += (_, _) => DepsPopover.Popdown();
        popoverContent.Append(preferencesButton);

        DepsPopover.Child = popoverContent;
        _popoverBuilt = true;
    }

    private void SetButtonVisible(bool visible)
    {
        Root.Visible = visible;
        if (Root.GetParent() is ViewHost host)
            host.Visible = visible;
    }
}
