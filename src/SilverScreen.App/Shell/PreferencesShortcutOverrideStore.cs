using Giral;
using SilverScreen.Core.Common;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Shell;

/// <summary>
///     Canonical command IDs used across SilverScreen's Giral <see cref="CommandRegistry" />.
/// </summary>
public static class SilverScreenCommands
{
    public const string Quit = "app.quit";
    public const string Preferences = "win.preferences";
    public const string Shortcuts = "win.shortcuts";
    public const string About = "win.about";
    public const string GoBack = "win.go-back";
    public const string Refresh = "win.refresh";
    public const string FocusSearch = "win.focus-search";
    public const string ToggleShellQueue = "win.toggle-queue";

    public const string TogglePause = "player.toggle-pause";
    public const string SeekBackward = "player.seek-backward";
    public const string SeekForward = "player.seek-forward";
    public const string StepFrameBackward = "player.step-frame-backward";
    public const string StepFrameForward = "player.step-frame-forward";
    public const string ToggleMute = "player.toggle-mute";
    public const string VolumeUp = "player.volume-up";
    public const string VolumeDown = "player.volume-down";
    public const string SeekToBeginning = "player.seek-beginning";
    public const string ReturnToShell = "player.return-to-shell";
    public const string ToggleVideoInfo = "player.toggle-video-info";
    public const string ToggleStats = "player.toggle-stats";
    public const string SpeedDecrease = "player.speed-decrease";
    public const string SpeedIncrease = "player.speed-increase";
    public const string NextVideo = "player.next-video";
    public const string PreviousVideo = "player.previous-video";
    public const string ToggleFullscreen = "player.toggle-fullscreen";
    public const string PreferredSubtitle = "player.preferred-subtitle";
    public const string ResumeOrSkip = "player.resume-or-skip";
    public const string TogglePlayerQueue = "player.toggle-queue";
}

/// <summary>
///     Bridges Giral's <see cref="IShortcutOverrideStore" /> with both SilverScreen's existing
///     <see cref="AppPreferences.Shortcuts" /> (preserving legacy user keybinds) and a NativeAOT-safe
///     <see cref="JsonShortcutOverrideStore" /> for arbitrary remapped window/application commands.
/// </summary>
public sealed class PreferencesShortcutOverrideStore : IShortcutOverrideStore
{
    private static readonly PlayerShortcutBindings Defaults = new();

    private static readonly (string CommandId, Func<PlayerShortcutBindings, EquatableArray<string>> Get,
        Action<PlayerShortcutBindings, EquatableArray<string>> Set)[] PlayerMappings =
        [
            (SilverScreenCommands.TogglePause, static b => b.TogglePause, static (b, v) => b.TogglePause = v),
            (SilverScreenCommands.SeekBackward, static b => b.SeekBackward, static (b, v) => b.SeekBackward = v),
            (SilverScreenCommands.SeekForward, static b => b.SeekForward, static (b, v) => b.SeekForward = v),
            (SilverScreenCommands.StepFrameBackward, static b => b.StepFrameBackward,
                static (b, v) => b.StepFrameBackward = v),
            (SilverScreenCommands.StepFrameForward, static b => b.StepFrameForward,
                static (b, v) => b.StepFrameForward = v),
            (SilverScreenCommands.ToggleMute, static b => b.ToggleMute, static (b, v) => b.ToggleMute = v),
            (SilverScreenCommands.VolumeUp, static b => b.VolumeUp, static (b, v) => b.VolumeUp = v),
            (SilverScreenCommands.VolumeDown, static b => b.VolumeDown, static (b, v) => b.VolumeDown = v),
            (SilverScreenCommands.SeekToBeginning, static b => b.SeekToBeginning,
                static (b, v) => b.SeekToBeginning = v),
            (SilverScreenCommands.ReturnToShell, static b => b.ReturnToShell, static (b, v) => b.ReturnToShell = v),
            (SilverScreenCommands.ToggleVideoInfo, static b => b.ToggleVideoInfo,
                static (b, v) => b.ToggleVideoInfo = v),
            (SilverScreenCommands.ToggleStats, static b => b.ToggleStats, static (b, v) => b.ToggleStats = v),
            (SilverScreenCommands.SpeedDecrease, static b => b.SpeedDecrease, static (b, v) => b.SpeedDecrease = v),
            (SilverScreenCommands.SpeedIncrease, static b => b.SpeedIncrease, static (b, v) => b.SpeedIncrease = v),
            (SilverScreenCommands.NextVideo, static b => b.NextVideo, static (b, v) => b.NextVideo = v),
            (SilverScreenCommands.PreviousVideo, static b => b.PreviousVideo, static (b, v) => b.PreviousVideo = v),
            (SilverScreenCommands.ToggleFullscreen, static b => b.ToggleFullscreen,
                static (b, v) => b.ToggleFullscreen = v),
            (SilverScreenCommands.PreferredSubtitle, static b => b.PreferredSubtitle,
                static (b, v) => b.PreferredSubtitle = v),
            (SilverScreenCommands.ResumeOrSkip, static b => b.ResumeOrSkip, static (b, v) => b.ResumeOrSkip = v),
            (SilverScreenCommands.TogglePlayerQueue, static b => b.ToggleQueue, static (b, v) => b.ToggleQueue = v)
        ];

    private readonly JsonShortcutOverrideStore _jsonStore;
    private readonly Func<IPreferencesService> _preferencesFactory;

    public PreferencesShortcutOverrideStore(
        Func<IPreferencesService> preferencesFactory,
        string? jsonPath = null)
    {
        _preferencesFactory = preferencesFactory ?? throw new ArgumentNullException(nameof(preferencesFactory));
        _jsonStore = new JsonShortcutOverrideStore(
            jsonPath ?? Path.Combine(ApplicationPaths.ConfigAppDirectory, "shortcuts.json"));
    }

    public IReadOnlyDictionary<string, string?> Load()
    {
        var result = new Dictionary<string, string?>(_jsonStore.Load(), StringComparer.Ordinal);

        // Migrate any customized legacy PlayerShortcutBindings entries that aren't already in shortcuts.json
        var bindings = _preferencesFactory().GetPreferences().Shortcuts;
        foreach (var (commandId, get, _) in PlayerMappings)
        {
            if (result.ContainsKey(commandId))
                continue;

            var current = get(bindings);
            var def = get(Defaults);
            if (current != def)
            {
                var trigger = JoinTriggers(current);
                result[commandId] = trigger;
            }
        }

        return result;
    }

    public void Save(IReadOnlyDictionary<string, string?> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        _jsonStore.Save(overrides);

        // Keep AppPreferences.Shortcuts synchronized for backwards compatibility with preferences.json
        var prefsService = _preferencesFactory();
        var prefs = prefsService.GetPreferences();
        var updated = prefs.Shortcuts with { };
        var changed = false;

        foreach (var (commandId, get, set) in PlayerMappings)
        {
            var desired = overrides.TryGetValue(commandId, out var trigger)
                ? SplitTriggers(trigger)
                : get(Defaults);

            if (get(updated) != desired)
            {
                set(updated, desired);
                changed = true;
            }
        }

        if (changed)
        {
            prefs.Shortcuts = updated;
            prefsService.SavePreferences(prefs);
        }
    }

    private static string? JoinTriggers(EquatableArray<string> keys)
    {
        var parts = keys.Where(static k => !string.IsNullOrWhiteSpace(k)).ToArray();
        return parts.Length == 0 ? null : string.Join('|', parts);
    }

    private static EquatableArray<string> SplitTriggers(string? trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger))
            return EquatableArray<string>.Empty;

        var parts = trigger.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? EquatableArray<string>.Empty : new EquatableArray<string>(parts);
    }
}