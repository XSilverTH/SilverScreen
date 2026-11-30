using Gtk;
using SilverScreen.Core.Common;
using AboutDialog = Adw.AboutDialog;

namespace SilverScreen.Shell;

internal static partial class ApplicationMetadata
{
    internal const string ApplicationId = "io.github.silverscreen.SilverScreen";
    internal const string IconName = ApplicationPaths.Slug;
    internal const string ApplicationName = ApplicationPaths.Name;
    private const string Copyright = "Copyright © XSilverTH";
    private const string DeveloperName = "XSilverTH";
    private const string IssueUrl = "https://github.com/XSilverTH/SilverScreen/issues";
    private const string SourceUrl = "https://github.com/XSilverTH/SilverScreen";

    internal static void PresentAboutDialog(Window parent)
    {
        var d = AboutDialog.New();
        d.ApplicationIcon = IconName;
        d.ApplicationName = ApplicationName;
        d.Version = Version;
        d.DeveloperName = DeveloperName;
        d.Developers = [DeveloperName];
        d.Comments = "A GTK 4 and Libadwaita desktop app for YouTube.";
        d.Copyright = Copyright;
        d.LicenseType = License.Gpl30;
        d.Website = SourceUrl;
        d.IssueUrl = IssueUrl;
        d.Present(parent);
    }
}
