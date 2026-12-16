namespace SilverScreen.Core.Common;

/// <summary>Provides user-facing recovery guidance for runtime dependencies.</summary>
public static class RuntimeDependencyGuidance
{
    public const string SecretServiceUnavailable =
        "Secret Service is unavailable. Unlock or start a Secret Service provider, such as GNOME Keyring, KWallet, or KeePassXC, then retry.";

    public const string LibMpvUnavailable =
        "Embedded playback requires libmpv. Install the libmpv runtime library, then restart SilverScreen.";

    public static string MpvUnavailable(string executablePath)
    {
        return
            $"MPV could not be started from '{FormatExecutablePath(executablePath)}'. Install MPV, then set its executable path in Preferences → MPV Configuration.";
    }

    private static string FormatExecutablePath(string executablePath)
    {
        return string.IsNullOrWhiteSpace(executablePath) ? "the empty path" : executablePath.Trim();
    }
}