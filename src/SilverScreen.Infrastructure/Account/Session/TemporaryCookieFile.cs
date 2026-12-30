using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;

namespace SilverScreen.Infrastructure.Account.Session;

/// <summary>Creates and reaps 0600 cookie files inside 0700 per-lease temporary directories.</summary>
public static class TemporaryCookieFile
{
    internal const string DirectoryPrefix = ApplicationPaths.Slug + "-cookies-";
    private const string IpcDirectoryPrefix = ApplicationPaths.Slug + "-mpv-";
    private static readonly TimeSpan DefaultStaleAge = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<string, byte> ActiveLeaseDirectories = new(StringComparer.Ordinal);
    private static readonly ILogger Logger = Log.ForContext(typeof(TemporaryCookieFile));

    static TemporaryCookieFile()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => WipeActiveLeases();
        try
        {
            PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => WipeActiveLeases());
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => WipeActiveLeases());
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Could not register POSIX signal handlers for cookie cleanup");
        }
    }

    public static string GetDefaultTempRoot()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return !string.IsNullOrWhiteSpace(xdg) && Directory.Exists(xdg) ? xdg : Path.GetTempPath();
    }

    public static CookieFileLease? CreateLease(string? cookieContent, string? tempRoot = null)
    {
        if (string.IsNullOrWhiteSpace(cookieContent))
            return null;

        var root = tempRoot ?? GetDefaultTempRoot();
        var directoryPath = Path.GetFullPath(
            Path.Combine(root, $"{DirectoryPrefix}{Environment.ProcessId}-{Guid.NewGuid():N}"));
        try
        {
            Directory.CreateDirectory(directoryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var cookieFilePath = Path.Combine(directoryPath, "cookies.txt");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            };
            using (var stream = new FileStream(cookieFilePath, options))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(cookieContent);
            }

            ActiveLeaseDirectories.TryAdd(directoryPath, 0);
            Logger.Debug("Created temporary cookie lease at {CookieFilePath}", cookieFilePath);
            return new CookieFileLease(cookieFilePath, () =>
            {
                try
                {
                    TryRemoveOwnedDirectory(new DirectoryInfo(directoryPath), DirectoryPrefix);
                }
                finally
                {
                    ActiveLeaseDirectories.TryRemove(directoryPath, out _);
                }
            });
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to create temporary cookie file in {TempRoot}", root);
            ActiveLeaseDirectories.TryRemove(directoryPath, out _);
            TryRemoveOwnedDirectory(new DirectoryInfo(directoryPath), DirectoryPrefix);
            return null;
        }
    }

    public static void SweepStale(TimeSpan? maxAge = null, string? tempRoot = null)
    {
        var age = maxAge ?? DefaultStaleAge;
        if (tempRoot is not null)
        {
            SweepDirectory(tempRoot, age);
            return;
        }

        var defaultRoot = GetDefaultTempRoot();
        SweepDirectory(defaultRoot, age);
        var fallbackRoot = Path.GetTempPath();
        if (!string.Equals(defaultRoot, fallbackRoot, StringComparison.Ordinal))
            SweepDirectory(fallbackRoot, age);
    }

    private static void WipeActiveLeases()
    {
        foreach (var directoryPath in ActiveLeaseDirectories.Keys)
        {
            TryRemoveOwnedDirectory(new DirectoryInfo(directoryPath), DirectoryPrefix);
            ActiveLeaseDirectories.TryRemove(directoryPath, out _);
        }
    }

    private static void SweepDirectory(string root, TimeSpan age)
    {
        try
        {
            var rootDir = new DirectoryInfo(root);
            if (!IsSafeDirectory(rootDir))
                return;

            var now = DateTime.UtcNow;
            var removed = 0;
            foreach (var prefix in new[] { DirectoryPrefix, IpcDirectoryPrefix })
            foreach (var dir in rootDir.EnumerateDirectories($"{prefix}*"))
            {
                if (prefix == DirectoryPrefix && !IsCookieLeaseDirectoryName(dir.Name))
                    continue;
                if (!IsSafeDirectory(dir) || !IsOrphanedOrStale(dir, prefix, age, now))
                    continue;
                if (TryRemoveOwnedDirectory(dir, prefix))
                    removed++;
            }

            if (removed > 0)
                Logger.Information("Removed {Count} stale temporary cookie/IPC entries from {TempRoot}", removed, root);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Stale temporary file sweep failed in {TempRoot}", root);
        }
    }

    private static bool TryRemoveOwnedDirectory(DirectoryInfo directory, string prefix)
    {
        try
        {
            if (!IsSafeDirectory(directory))
                return false;

            var expectedName = prefix == DirectoryPrefix ? "cookies.txt" : "mpv.sock";
            foreach (var entry in directory.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly).ToList())
            {
                if (entry is not FileInfo file ||
                    !string.Equals(file.Name, expectedName, StringComparison.Ordinal) ||
                    (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    file.LinkTarget is not null)
                    continue;

                try
                {
                    File.Delete(file.FullName);
                }
                catch
                {
                    /* best-effort */
                }
            }

            directory.Delete(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSafeDirectory(DirectoryInfo directory)
    {
        try
        {
            return directory.Exists &&
                   (directory.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
                   FileAttributes.Directory;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCookieLeaseDirectoryName(string name)
    {
        if (!name.StartsWith(DirectoryPrefix, StringComparison.Ordinal))
            return false;

        var suffix = name[DirectoryPrefix.Length..];
        var dash = suffix.IndexOf('-');
        return dash > 0 && dash < suffix.Length - 1 && suffix.IndexOf('-', dash + 1) < 0 &&
               int.TryParse(suffix.AsSpan(0, dash), out var pid) && pid > 0 &&
               Guid.TryParseExact(suffix[(dash + 1)..], "N", out _);
    }

    private static bool IsOrphanedOrStale(DirectoryInfo directory, string prefix, TimeSpan maxAge, DateTime now)
    {
        var suffix = directory.Name.AsSpan(prefix.Length);
        var dash = suffix.IndexOf('-');
        if (dash <= 0 || !int.TryParse(suffix[..dash], out var pid) || pid <= 0)
            return now - directory.LastWriteTimeUtc >= maxAge;

        if (pid == Environment.ProcessId)
            return !ActiveLeaseDirectories.ContainsKey(Path.GetFullPath(directory.FullName));

        return !Directory.Exists($"/proc/{pid}") || now - directory.LastWriteTimeUtc >= maxAge;
    }
}