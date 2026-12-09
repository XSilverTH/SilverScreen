using Giral;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Shell;

/// <summary>
///     Persists main window geometry through SilverScreen's <see cref="IPreferencesService" />.
///     Paired with <see cref="WindowStateOptions.WithoutFullscreen" /> so transient player fullscreen
///     state is never persisted across launches.
/// </summary>
public sealed class PreferencesWindowStateStore(IPreferencesService preferencesService) : IWindowStateStore
{
    private readonly IPreferencesService _preferences =
        preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));

    public WindowState? Load(string key)
    {
        var prefs = _preferences.GetPreferences();
        if (prefs.WindowWidth <= 0 || prefs.WindowHeight <= 0)
            return null;

        return new WindowState(prefs.WindowWidth, prefs.WindowHeight, prefs.WindowMaximized, Fullscreen: false);
    }

    public void Save(string key, WindowState state)
    {
        var prefs = _preferences.GetPreferences();
        prefs.WindowWidth = state.Width;
        prefs.WindowHeight = state.Height;
        prefs.WindowMaximized = state.Maximized;
        _preferences.SavePreferences(prefs);
    }
}
