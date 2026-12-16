using Giral;
using SilverScreen.Core.Common;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Tests.Shell;

public sealed class PreferencesGiralStoresTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"silverscreen-giral-stores-{Guid.NewGuid():N}");

    public PreferencesGiralStoresTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    [Fact]
    public void WindowStateStore_ReturnsNullWhenDimensionsAreUnset()
    {
        var prefs = new FakePreferencesService(new AppPreferences { WindowWidth = 0, WindowHeight = 0 });
        var store = new PreferencesWindowStateStore(prefs);

        Assert.Null(store.Load("main"));
    }

    [Fact]
    public void WindowStateStore_SavesAndLoadsDimensionsAndMaximized_WithoutPersistingFullscreen()
    {
        var prefs = new FakePreferencesService(new AppPreferences());
        var store = new PreferencesWindowStateStore(prefs);

        store.Save("main", new WindowState(1440, 900, true, true));

        var loaded = store.Load("main");
        Assert.True(loaded.HasValue);
        Assert.Equal(1440, loaded.Value.Width);
        Assert.Equal(900, loaded.Value.Height);
        Assert.True(loaded.Value.Maximized);
        Assert.False(loaded.Value.Fullscreen);
        Assert.Equal(1440, prefs.Current.WindowWidth);
        Assert.Equal(900, prefs.Current.WindowHeight);
        Assert.True(prefs.Current.WindowMaximized);
    }

    [Fact]
    public void ShortcutOverrideStore_MigratesCustomizedLegacyPlayerBindings_OnFirstLoad()
    {
        var jsonPath = Path.Combine(_tempDir, "shortcuts.json");
        var initial = new AppPreferences
        {
            Shortcuts = new PlayerShortcutBindings
            {
                TogglePause = new EquatableArray<string>(["p", "space"]),
                ToggleMute = EquatableArray<string>.Empty
            }
        };
        var prefs = new FakePreferencesService(initial);
        var store = new PreferencesShortcutOverrideStore(() => prefs, jsonPath);

        var loaded = store.Load();

        Assert.Equal("p|space", loaded[SilverScreenCommands.TogglePause]);
        Assert.True(loaded.ContainsKey(SilverScreenCommands.ToggleMute));
        Assert.Null(loaded[SilverScreenCommands.ToggleMute]);
        Assert.False(loaded.ContainsKey(SilverScreenCommands.ToggleFullscreen));
    }

    [Fact]
    public void ShortcutOverrideStore_SavesOverridesToJsonAndSynchronizesAppPreferences()
    {
        var jsonPath = Path.Combine(_tempDir, "shortcuts.json");
        var prefs = new FakePreferencesService(new AppPreferences());
        var store = new PreferencesShortcutOverrideStore(() => prefs, jsonPath);

        store.Save(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [SilverScreenCommands.TogglePause] = "p",
            [SilverScreenCommands.Preferences] = "<Control><Alt>p",
            [SilverScreenCommands.ToggleStats] = null
        });

        Assert.True(File.Exists(jsonPath));
        Assert.Equal(["p"], prefs.Current.Shortcuts.TogglePause);
        Assert.Empty(prefs.Current.Shortcuts.ToggleStats);

        var reloaded = store.Load();
        Assert.Equal("p", reloaded[SilverScreenCommands.TogglePause]);
        Assert.Equal("<Control><Alt>p", reloaded[SilverScreenCommands.Preferences]);
        Assert.True(reloaded.ContainsKey(SilverScreenCommands.ToggleStats));
        Assert.Null(reloaded[SilverScreenCommands.ToggleStats]);

        // Clearing overrides restores default legacy player bindings
        store.Save(new Dictionary<string, string?>(StringComparer.Ordinal));
        Assert.Equal(new PlayerShortcutBindings().TogglePause, prefs.Current.Shortcuts.TogglePause);
        Assert.Equal(new PlayerShortcutBindings().ToggleStats, prefs.Current.Shortcuts.ToggleStats);
    }

    private sealed class FakePreferencesService(AppPreferences current) : IPreferencesService
    {
        public AppPreferences Current { get; private set; } = current;
        public event EventHandler<AppPreferences>? PreferencesChanged;

        public AppPreferences GetPreferences()
        {
            return Current;
        }

        public void SavePreferences(AppPreferences preferences)
        {
            Current = preferences;
            PreferencesChanged?.Invoke(this, preferences);
        }
    }
}