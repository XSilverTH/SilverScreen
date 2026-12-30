namespace SilverScreen.Core.Common;

/// <summary>Canonical application identity, per-user XDG directories, and POSIX executable lookup.</summary>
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

    public static string? TryFindExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return null;

        var trimmed = executablePath.Trim();
        if (Path.IsPathFullyQualified(trimmed) ||
            trimmed.Contains(Path.DirectorySeparatorChar) ||
            trimmed.Contains(Path.AltDirectorySeparatorChar))
            return IsExecutableFile(trimmed) ? trimmed : null;

        var searchPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(searchPath))
            return null;

        foreach (var directory in searchPath.Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(string.IsNullOrEmpty(directory) ? Environment.CurrentDirectory : directory,
                trimmed);
            if (IsExecutableFile(candidate))
                return candidate;
        }

        return null;
    }

    public static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            const UnixFileMode executeBits =
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & executeBits) != 0;
        }
        catch
        {
            return false;
        }
    }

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