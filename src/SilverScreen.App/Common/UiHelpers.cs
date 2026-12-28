using Adw;
using Gdk;
using Gio;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using Action = System.Action;
using Task = System.Threading.Tasks.Task;
using UriLauncher = Gtk.UriLauncher;
using Window = Gtk.Window;

namespace SilverScreen.Common;

/// <summary>
///     Shared SilverScreen UI helpers for links, popovers, CSS toggling, theme colors, playback toasts, and
///     dispatcher marshaling.
/// </summary>
internal static class UiHelpers
{
    private static readonly ILogger Logger = Log.ForContext(typeof(UiHelpers));

    public static void SetCssClass(this Widget widget, string cssClass, bool active)
    {
        if (active)
            widget.AddCssClass(cssClass);
        else
            widget.RemoveCssClass(cssClass);
    }

    public static void PopdownAncestorPopover(this Widget? widget)
    {
        for (var parent = widget?.GetParent(); parent is not null; parent = parent.GetParent())
            if (parent is Popover popover)
            {
                popover.Popdown();
                return;
            }
    }

    public static void TryDispatch(this IUiDispatcher dispatcher, Action action)
    {
        try
        {
            if (dispatcher.CheckAccess())
                action();
            else
                dispatcher.Post(action);
        }
        catch (InvalidOperationException)
        {
            // Dispatcher sealed or view lifetime already retired during shutdown.
        }
    }

    public static string GetAccentColorHex(string fallback = "#78aeed")
    {
        try
        {
            var rgba = StyleManager.GetDefault().GetAccentColorRgba();
            var r = (int)Math.Clamp(Math.Round(rgba.Red * 255), 0, 255);
            var g = (int)Math.Clamp(Math.Round(rgba.Green * 255), 0, 255);
            var b = (int)Math.Clamp(Math.Round(rgba.Blue * 255), 0, 255);
            return $"#{r:x2}{g:x2}{b:x2}";
        }
        catch
        {
            return fallback;
        }
    }

    public static RGBA GetAccentColorRgba()
    {
        try
        {
            return StyleManager.GetDefault().GetAccentColorRgba();
        }
        catch
        {
            return new RGBA { Red = 0.21f, Green = 0.52f, Blue = 0.89f, Alpha = 1.0f };
        }
    }

    public static async Task OpenExternalUrlAsync(
        Widget? anchor,
        string url,
        INotificationService? notifications = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            var launcher = UriLauncher.New(url);
            await launcher.LaunchAsync(anchor?.GetRoot() as Window);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Could not launch external URL {Url}; copying to clipboard", url);
            try
            {
                anchor?.GetClipboard().SetText(url);
                notifications?.ShowToast("Copied link to clipboard");
            }
            catch
            {
                notifications?.ShowToast("Could not open link");
            }
        }
    }

    public static async Task PlayAndToastAsync(
        IPlaybackModeRoutingService playbackRouting,
        PlaybackRequest request,
        INotificationService? notifications,
        string context,
        bool alternate = false,
        string? fallbackTitle = null)
    {
        try
        {
            var result = alternate
                ? await playbackRouting.PlayAlternateAsync(request).ConfigureAwait(false)
                : await playbackRouting.PlayAsync(request).ConfigureAwait(false);
            if (!PlaybackResult.IsSuccessStatus(result))
                notifications?.ShowToast(result);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Playback failed from {Context}", context);
            notifications?.ShowToast(string.IsNullOrWhiteSpace(fallbackTitle)
                ? DiagnosticSanitizer.Sanitize(ex.Message)
                : $"Could not play “{fallbackTitle}”.");
        }
    }

    public static void ShowContextMenuAt(
        ref PopoverMenu? menu,
        Menu model,
        Widget anchor,
        int x,
        int y,
        bool hasArrow = false)
    {
        if (menu is null)
        {
            menu = PopoverMenu.NewFromModel(model);
            menu.SetParent(anchor);
            menu.HasArrow = hasArrow;
        }
        else
        {
            menu.MenuModel = model;
        }

        menu.SetPointingTo(new Rectangle { X = x, Y = y, Width = 1, Height = 1 });
        menu.Popup();
    }
}

internal readonly record struct DownloadJobsSummary(
    int ActiveCount,
    int PausedCount,
    int FailedCount,
    int CompletedCount,
    double TotalBytesPerSecond,
    double AverageProgress,
    double PausedAverageProgress)
{
    public static DownloadJobsSummary Compute(IReadOnlyList<DownloadJob> jobs)
    {
        var active = 0;
        var paused = 0;
        var failed = 0;
        var completed = 0;
        var totalSpeed = 0.0;
        var activeProgressSum = 0.0;
        var pausedProgressSum = 0.0;

        foreach (var job in jobs)
            if (job.IsActive)
            {
                active++;
                activeProgressSum += job.Status == DownloadJobStatus.PostProcessing
                    ? 1.0
                    : Math.Clamp(job.ProgressFraction, 0, 1);
                if (job.SpeedBytesPerSecond is > 0)
                    totalSpeed += job.SpeedBytesPerSecond.Value;
            }
            else
            {
                switch (job.Status)
                {
                    case DownloadJobStatus.Paused:
                        paused++;
                        pausedProgressSum += Math.Clamp(job.ProgressFraction, 0, 1);
                        break;
                    case DownloadJobStatus.Failed:
                        failed++;
                        break;
                    case DownloadJobStatus.Completed:
                        completed++;
                        break;
                }
            }

        return new DownloadJobsSummary(
            active,
            paused,
            failed,
            completed,
            totalSpeed,
            active > 0 ? Math.Clamp(activeProgressSum / active, 0, 1) : 0,
            paused > 0 ? Math.Clamp(pausedProgressSum / paused, 0, 1) : 0);
    }
}