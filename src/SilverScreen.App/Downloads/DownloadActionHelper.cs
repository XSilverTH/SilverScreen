using Giral;
using Giral.Adwaita;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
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
    DownloadPlaylistTarget? Playlist = null,
    bool IsManageOffline = false,
    AvailableVideoTracks? InitialAvailableTracks = null);

/// <summary>Result returned by <see cref="DownloadOptionsDialog" /> upon confirmation.</summary>
public sealed record DownloadOptionsResult(
    DownloadOptions Options,
    DownloadPreset? SavedPreset = null);

/// <summary>Shared adaptive download menu/trigger coordinator.</summary>
public static class DownloadActionHelper
{
    private static readonly ILogger Logger = Log.ForContext(typeof(DownloadActionHelper));

    public static DownloadTriggerBehavior GetBehavior(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return preferences.DownloadPresets.Length switch
        {
            0 => DownloadTriggerBehavior.OpenDialog,
            1 when !preferences.ShowCustomDownloadOption => DownloadTriggerBehavior.ImmediatePreset,
            _ => DownloadTriggerBehavior.ShowPresetMenu
        };
    }

    public static void HandleButtonTrigger(
        Widget anchorWidget, ViewContext context, Func<IReadOnlyList<VideoSummary>> getVideos,
        IPreferencesService preferencesService, IDownloadService downloadService,
        INotificationService? notifications, ref PresetPopoverHandle? popoverHandle)
    {
        var videos = getVideos();
        if (videos.Count == 0) return;

        var prefs = preferencesService.GetPreferences();
        switch (GetBehavior(prefs))
        {
            case DownloadTriggerBehavior.OpenDialog:
                PresentOptionsDialog(anchorWidget, context, videos, downloadService, notifications);
                break;
            case DownloadTriggerBehavior.ImmediatePreset:
                var preset = prefs.DownloadPresets[0];
                EnqueueAsync(videos, preset.Options, preset.Name, downloadService, notifications).FireAndForget(Logger);
                break;
            case DownloadTriggerBehavior.ShowPresetMenu:
                ShowPresetPopover(anchorWidget, context, getVideos, preferencesService, downloadService, notifications,
                    ref popoverHandle);
                break;
        }
    }

    public static void PopulateMenuSection(
        MenuBuilder menuBuilder, ActionScope actions, LifetimeScope routeLifetime,
        AppPreferences preferences, Func<IReadOnlyList<VideoSummary>> getVideos,
        Widget parentWidget, ViewContext context, IDownloadService downloadService,
        INotificationService? notifications)
    {
        PopulatePresets(menuBuilder, actions, routeLifetime, preferences, "dl",
            false,
            preset =>
            {
                var videos = getVideos();
                if (videos.Count > 0)
                    EnqueueAsync(videos, preset.Options, preset.Name, downloadService, notifications)
                        .FireAndForget(Logger);
            },
            () =>
            {
                var videos = getVideos();
                if (videos.Count > 0)
                    PresentOptionsDialog(parentWidget, context, videos, downloadService, notifications);
            });
    }

    public static void PopulatePlaylistMenuSection(
        MenuBuilder menuBuilder, ActionScope actions, LifetimeScope routeLifetime,
        AppPreferences preferences, Func<DownloadPlaylistTarget?> getPlaylist,
        Widget parentWidget, ViewContext context, IDownloadService downloadService,
        INotificationService? notifications)
    {
        PopulatePresets(menuBuilder, actions, routeLifetime, preferences, "dl-pl",
            true,
            preset =>
            {
                if (getPlaylist() is { } playlist)
                    EnqueuePlaylistAsync(playlist, preset.Options, preset.Name, downloadService, notifications)
                        .FireAndForget(Logger);
            },
            () =>
            {
                if (getPlaylist() is { } playlist)
                    PresentPlaylistOptionsDialog(parentWidget, context, playlist, downloadService, notifications);
            });
    }

    private static void PopulatePresets(
        MenuBuilder menuBuilder, ActionScope actions, LifetimeScope routeLifetime,
        AppPreferences preferences, string prefix, bool includeCustomWhenEmpty,
        Action<DownloadPreset> onPreset, Action onCustom)
    {
        var presets = preferences.DownloadPresets;
        for (var i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            var actionName = $"{prefix}-preset-{i}";
            actions.Add(actionName, () => onPreset(preset), routeLifetime: routeLifetime);
            menuBuilder.Item(preset.Name, $"{actions.Prefix}.{actionName}");
        }

        if (!preferences.ShowCustomDownloadOption && (!includeCustomWhenEmpty || presets.Length > 0))
            return;

        var customName = $"{prefix}-custom";
        actions.Add(customName, onCustom, routeLifetime: routeLifetime);
        menuBuilder.Item("Custom…", $"{actions.Prefix}.{customName}");
    }

    public static void PresentPlaylistOptionsDialog(
        Widget parentWidget, ViewContext context, DownloadPlaylistTarget playlist,
        IDownloadService downloadService, INotificationService? notifications,
        DownloadOptions? initialOptions = null)
    {
        PresentDialogCoreAsync(parentWidget, context,
                new DownloadOptionsRequest([], initialOptions, Playlist: playlist),
                opts => EnqueuePlaylistAsync(playlist, opts, null, downloadService, notifications))
            .FireAndForget(Logger);
    }

    public static void PresentOptionsDialog(
        Widget parentWidget, ViewContext context, IReadOnlyList<VideoSummary> videos,
        IDownloadService downloadService, INotificationService? notifications,
        DownloadOptions? initialOptions = null,
        AvailableVideoTracks? initialAvailableTracks = null)
    {
        if (videos.Count == 0) return;
        PresentDialogCoreAsync(parentWidget, context,
                new DownloadOptionsRequest(videos, initialOptions, InitialAvailableTracks: initialAvailableTracks),
                opts => EnqueueAsync(videos, opts, null, downloadService, notifications))
            .FireAndForget(Logger);
    }

    public static void PresentManageOfflineDialog(
        Widget parentWidget, ViewContext context, VideoSummary video,
        AvailableVideoTracks? initialAvailableTracks = null)
    {
        ArgumentNullException.ThrowIfNull(video);
        parentWidget
            .ShowDialogAsync<DownloadOptionsDialog, DownloadOptionsRequest, DownloadOptionsResult>(
                context,
                new DownloadOptionsRequest([video], IsManageOffline: true,
                    InitialAvailableTracks: initialAvailableTracks))
            .FireAndForget(Logger);
    }

    private static async Task PresentDialogCoreAsync(
        Widget parentWidget, ViewContext context, DownloadOptionsRequest request,
        Func<DownloadOptions, Task> onConfirmed, CancellationToken ct = default)
    {
        var result = await parentWidget
            .ShowDialogAsync<DownloadOptionsDialog, DownloadOptionsRequest, DownloadOptionsResult>(
                context, request, cancellationToken: ct);
        if (result is { HasResponse: true, Value: { } confirmed })
            await onConfirmed(confirmed.Options).ConfigureAwait(false);
    }

    public static Task EnqueuePlaylistAsync(
        DownloadPlaylistTarget playlist, DownloadOptions options, string? presetName,
        IDownloadService downloadService, INotificationService? notifications)
    {
        return EnqueueCoreAsync(
            () => downloadService.EnqueuePlaylistAsync(new PlaylistDownloadEnqueueRequest(
                playlist.PlaylistId, playlist.Title, playlist.ThumbnailUrl, playlist.ItemCount, options, presetName)),
            notifications, "Could not start playlist download. Try again.");
    }

    public static Task EnqueueAsync(
        IReadOnlyList<VideoSummary> videos, DownloadOptions options, string? presetName,
        IDownloadService downloadService, INotificationService? notifications)
    {
        return EnqueueCoreAsync(
            () => downloadService.EnqueueAsync(new DownloadEnqueueRequest(videos, options, presetName)),
            notifications, "Could not start download. Try again.");
    }

    private static async Task EnqueueCoreAsync(
        Func<Task<DownloadEnqueueResult>> enqueue, INotificationService? notifications, string errorMessage)
    {
        try
        {
            var result = await enqueue().ConfigureAwait(false);
            notifications?.ShowToast(result.SummaryMessage);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to enqueue download");
            notifications?.ShowToast(errorMessage);
        }
    }

    private static void ShowPresetPopover(
        Widget anchorWidget, ViewContext context, Func<IReadOnlyList<VideoSummary>> getVideos,
        IPreferencesService preferencesService, IDownloadService downloadService,
        INotificationService? notifications, ref PresetPopoverHandle? popoverHandle)
    {
        popoverHandle?.Dispose();
        popoverHandle = null;

        var scope = context.Lifetime.CreateChild();
        var actions = ActionScope.ForWidget(anchorWidget, "dlpop", scope, context.Dispatcher);
        var builder = NativeMenu.Create();
        PopulateMenuSection(builder, actions, scope, preferencesService.GetPreferences(), getVideos,
            anchorWidget, context, downloadService, notifications);

        var popover = PopoverMenu.NewFromModel(builder.Menu);
        popover.SetParent(anchorWidget);
        popoverHandle = new PresetPopoverHandle(popover, scope);
        popover.Popup();
    }

    public static string FormatBytes(long bytes)
    {
        return TimeFormatting.FormatBytes(bytes);
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        return bytesPerSecond <= 0 ? string.Empty : $"{FormatBytes((long)bytesPerSecond)}/s";
    }

    public static string FormatEta(TimeSpan eta)
    {
        return TimeFormatting.FormatClockDuration(eta, true);
    }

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
                if (popover.Visible) popover.Popdown();
                if (popover.GetParent() is not null) popover.Unparent();
            }

            _scope?.Retire();
            _scope = null;
        }
    }
}