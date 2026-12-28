using Giral;
using Giral.Adwaita;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Downloads;

public enum DownloadTriggerBehavior
{
    OpenDialog = 0,
    ImmediatePreset = 1,
    ShowPresetMenu = 2
}

public sealed record DownloadPlaylistTarget(
    string PlaylistId,
    string Title,
    string? ThumbnailUrl,
    int? ItemCount);

/// <summary>Input parameter passed to <see cref="DownloadOptionsDialog" /> via Giral managed dialog presentation.</summary>
public sealed record DownloadOptionsRequest(
    IReadOnlyList<VideoSummary> Videos,
    DownloadOptions? InitialOptions = null,
    bool IsPresetEditor = false,
    DownloadPreset? EditingPreset = null,
    DownloadPlaylistTarget? Playlist = null);

/// <summary>Result returned by <see cref="DownloadOptionsDialog" /> upon confirmation.</summary>
public sealed record DownloadOptionsResult(
    DownloadOptions Options,
    DownloadPreset? SavedPreset = null);

/// <summary>
///     Shared adaptive download menu/trigger coordinator used across video cards,
///     the embedded player header bar, and the Watch Queue footer.
/// </summary>
public static class DownloadActionHelper
{
    private static readonly ILogger Logger = Log.ForContext(typeof(DownloadActionHelper));

    public static DownloadTriggerBehavior GetBehavior(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var count = preferences.DownloadPresets.Length;
        return count switch
        {
            0 => DownloadTriggerBehavior.OpenDialog,
            1 when !preferences.ShowCustomDownloadOption => DownloadTriggerBehavior.ImmediatePreset,
            _ => DownloadTriggerBehavior.ShowPresetMenu
        };
    }

    public static void HandleButtonTrigger(
        Widget anchorWidget,
        ViewContext context,
        Func<IReadOnlyList<VideoSummary>> getVideos,
        IPreferencesService preferencesService,
        IDownloadService downloadService,
        INotificationService? notifications,
        ref PresetPopoverHandle? popoverHandle)
    {
        var videos = getVideos();
        if (videos.Count == 0)
            return;

        var prefs = preferencesService.GetPreferences();
        switch (GetBehavior(prefs))
        {
            case DownloadTriggerBehavior.OpenDialog:
                PresentOptionsDialog(anchorWidget, context, videos, downloadService, notifications);
                break;

            case DownloadTriggerBehavior.ImmediatePreset:
                var preset = prefs.DownloadPresets[0];
                EnqueueAsync(videos, preset.Options, preset.Name, downloadService, notifications)
                    .FireAndForget(Logger);
                break;

            case DownloadTriggerBehavior.ShowPresetMenu:
                ShowPresetPopover(anchorWidget, context, getVideos, preferencesService, downloadService, notifications,
                    ref popoverHandle);
                break;
        }
    }

    public static void PopulateMenuSection(
        MenuBuilder menuBuilder,
        ActionScope actions,
        LifetimeScope routeLifetime,
        AppPreferences preferences,
        Func<IReadOnlyList<VideoSummary>> getVideos,
        Widget parentWidget,
        ViewContext context,
        IDownloadService downloadService,
        INotificationService? notifications)
    {
        var presets = preferences.DownloadPresets;
        for (var i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            var actionName = $"dl-preset-{i}";
            actions.Add(actionName, () =>
            {
                var videos = getVideos();
                if (videos.Count > 0)
                    EnqueueAsync(videos, preset.Options, preset.Name, downloadService, notifications)
                        .FireAndForget(Logger);
            }, routeLifetime: routeLifetime);
            menuBuilder.Item(preset.Name, $"{actions.Prefix}.{actionName}");
        }

        if (!preferences.ShowCustomDownloadOption) return;
        {
            actions.Add("dl-custom", () =>
            {
                var videos = getVideos();
                if (videos.Count > 0)
                    PresentOptionsDialog(parentWidget, context, videos, downloadService,
                        notifications);
            }, routeLifetime: routeLifetime);
            menuBuilder.Item("Custom…", $"{actions.Prefix}.dl-custom");
        }
    }

    public static void PopulatePlaylistMenuSection(
        MenuBuilder menuBuilder,
        ActionScope actions,
        LifetimeScope routeLifetime,
        AppPreferences preferences,
        Func<DownloadPlaylistTarget?> getPlaylist,
        Widget parentWidget,
        ViewContext context,
        IDownloadService downloadService,
        INotificationService? notifications)
    {
        var presets = preferences.DownloadPresets;
        for (var i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            var actionName = $"dl-pl-preset-{i}";
            actions.Add(actionName, () =>
            {
                if (getPlaylist() is { } playlist)
                    EnqueuePlaylistAsync(playlist, preset.Options, preset.Name, downloadService, notifications)
                        .FireAndForget(Logger);
            }, routeLifetime: routeLifetime);
            menuBuilder.Item(preset.Name, $"{actions.Prefix}.{actionName}");
        }

        if (!preferences.ShowCustomDownloadOption && presets.Length > 0)
            return;

        actions.Add("dl-pl-custom", () =>
        {
            if (getPlaylist() is { } playlist)
                PresentPlaylistOptionsDialog(parentWidget, context, playlist, downloadService, notifications);
        }, routeLifetime: routeLifetime);
        menuBuilder.Item("Custom…", $"{actions.Prefix}.dl-pl-custom");
    }

    public static void PresentPlaylistOptionsDialog(
        Widget parentWidget,
        ViewContext context,
        DownloadPlaylistTarget playlist,
        IDownloadService downloadService,
        INotificationService? notifications,
        DownloadOptions? initialOptions = null)
    {
        PresentPlaylistOptionsDialogAsync(parentWidget, context, playlist, downloadService, notifications,
                initialOptions)
            .FireAndForget(Logger);
    }

    private static async Task PresentPlaylistOptionsDialogAsync(
        Widget parentWidget,
        ViewContext context,
        DownloadPlaylistTarget playlist,
        IDownloadService downloadService,
        INotificationService? notifications,
        DownloadOptions? initialOptions = null,
        CancellationToken ct = default)
    {
        var result = await parentWidget
            .ShowDialogAsync<DownloadOptionsDialog, DownloadOptionsRequest, DownloadOptionsResult>(
                context,
                new DownloadOptionsRequest([], initialOptions, Playlist: playlist),
                cancellationToken: ct);

        if (result is { HasResponse: true, Value: { } confirmed })
            await EnqueuePlaylistAsync(playlist, confirmed.Options, null, downloadService, notifications)
                .ConfigureAwait(false);
    }

    public static async Task EnqueuePlaylistAsync(
        DownloadPlaylistTarget playlist,
        DownloadOptions options,
        string? presetName,
        IDownloadService downloadService,
        INotificationService? notifications)
    {
        try
        {
            var result = await downloadService
                .EnqueuePlaylistAsync(new PlaylistDownloadEnqueueRequest(
                    playlist.PlaylistId,
                    playlist.Title,
                    playlist.ThumbnailUrl,
                    playlist.ItemCount,
                    options,
                    presetName))
                .ConfigureAwait(false);
            notifications?.ShowToast(result.SummaryMessage);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to enqueue playlist download");
            notifications?.ShowToast("Could not start playlist download. Try again.");
        }
    }

    public static void PresentOptionsDialog(
        Widget parentWidget,
        ViewContext context,
        IReadOnlyList<VideoSummary> videos,
        IDownloadService downloadService,
        INotificationService? notifications,
        DownloadOptions? initialOptions = null)
    {
        if (videos.Count == 0)
            return;

        PresentOptionsDialogAsync(parentWidget, context, videos, downloadService, notifications, initialOptions)
            .FireAndForget(Logger);
    }

    private static async Task PresentOptionsDialogAsync(
        Widget parentWidget,
        ViewContext context,
        IReadOnlyList<VideoSummary> videos,
        IDownloadService downloadService,
        INotificationService? notifications,
        DownloadOptions? initialOptions = null,
        CancellationToken ct = default)
    {
        if (videos.Count == 0)
            return;

        var result = await parentWidget
            .ShowDialogAsync<DownloadOptionsDialog, DownloadOptionsRequest, DownloadOptionsResult>(
                context,
                new DownloadOptionsRequest(videos, initialOptions),
                cancellationToken: ct);

        if (result is { HasResponse: true, Value: { } confirmed })
            await EnqueueAsync(videos, confirmed.Options, null, downloadService, notifications).ConfigureAwait(false);
    }

    public static async Task EnqueueAsync(
        IReadOnlyList<VideoSummary> videos,
        DownloadOptions options,
        string? presetName,
        IDownloadService downloadService,
        INotificationService? notifications)
    {
        try
        {
            var result = await downloadService
                .EnqueueAsync(new DownloadEnqueueRequest(videos, options, presetName))
                .ConfigureAwait(false);
            notifications?.ShowToast(result.SummaryMessage);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to enqueue download");
            notifications?.ShowToast("Could not start download. Try again.");
        }
    }

    private static void ShowPresetPopover(
        Widget anchorWidget,
        ViewContext context,
        Func<IReadOnlyList<VideoSummary>> getVideos,
        IPreferencesService preferencesService,
        IDownloadService downloadService,
        INotificationService? notifications,
        ref PresetPopoverHandle? popoverHandle)
    {
        popoverHandle?.Dispose();
        popoverHandle = null;

        var scope = context.Lifetime.CreateChild();
        var actions = ActionScope.ForWidget(anchorWidget, "dlpop", scope, context.Dispatcher);
        var builder = NativeMenu.Create();
        PopulateMenuSection(
            builder,
            actions,
            scope,
            preferencesService.GetPreferences(),
            getVideos,
            anchorWidget,
            context,
            downloadService,
            notifications);

        var popover = PopoverMenu.NewFromModel(builder.Menu);
        popover.SetParent(anchorWidget);
        popoverHandle = new PresetPopoverHandle(popover, scope);
        popover.Popup();
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        var kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        var mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        var gb = mb / 1024.0;
        return $"{gb:0.##} GB";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        return bytesPerSecond <= 0 ? string.Empty : $"{FormatBytes((long)bytesPerSecond)}/s";
    }

    public static string FormatEta(TimeSpan eta)
    {
        return eta.TotalHours >= 1
            ? $"{(int)eta.TotalHours}:{eta.Minutes:00}:{eta.Seconds:00}"
            : $"{(int)eta.TotalMinutes}:{eta.Seconds:00}";
    }

    /// <summary>Owns a transient preset popover and its scoped action lifetime.</summary>
    public sealed class PresetPopoverHandle : IDisposable
    {
        private PopoverMenu? _popover;
        private LifetimeScope? _scope;

        internal PresetPopoverHandle(PopoverMenu popover, LifetimeScope scope)
        {
            _popover = popover;
            _scope = scope;
        }

        public void Dispose()
        {
            if (_popover is { } popover)
            {
                _popover = null;
                if (popover.Visible)
                    popover.Popdown();
                if (popover.GetParent() is not null)
                    popover.Unparent();
            }

            _scope?.Retire();
            _scope = null;
        }
    }
}