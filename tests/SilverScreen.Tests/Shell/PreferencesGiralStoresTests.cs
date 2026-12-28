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