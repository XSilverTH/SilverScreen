namespace SilverScreen.Core.Common;

/// <summary>Canonical application identity and per-user data directories.</summary>
public static class ApplicationPaths
{
    public const string Name = "SilverScreen";
    public const string Slug = "silverscreen";

    private static string ConfigDirectory => GetXdgDirectory("XDG_CONFIG_HOME", ".config");
    private static string DataDirectory => GetXdgDirectory("XDG_DATA_HOME", Path.Combine(".local", "share"));
    private static string CacheDirectory => GetXdgDirectory("XDG_CACHE_HOME", ".cache");
    private static string StateDirectory => GetXdgDirectory("XDG_STATE_HOME", Path.Combine(".local", "state"));

    public static string ConfigAppDirectory => Path.Combine(ConfigDirectory, Name);
    public static string DataAppDirectory => Path.Combine(DataDirectory, Name);
    public static string CacheAppDirectory => Path.Combine(CacheDirectory, Name);
    public static string StateAppDirectory => Path.Combine(StateDirectory, Name);

    private static string GetXdgDirectory(string variableName, string fallbackRelativePath)
    {
        var configuredPath = Environment.GetEnvironmentVariable(variableName);
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return configuredPath;

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userHome)
            ? Path.GetTempPath()
            : Path.Combine(userHome, fallbackRelativePath);
    }
}