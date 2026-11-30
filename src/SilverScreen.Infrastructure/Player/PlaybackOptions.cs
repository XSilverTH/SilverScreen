using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Player;

public sealed class PlaybackOptions
{
    public string MpvExecutablePath { get; init; } = AppPreferences.DefaultMpvExecutablePath;
    public string YtDlpExecutablePath { get; init; } = AppPreferences.DefaultYtDlpExecutablePath;


    public bool ExternalMpvEnabled { get; init; } = true;

    public string VideoQuality { get; init; } = AppPreferences.DefaultVideoQuality.ToPersistedString();
    public PreferredVideoCodec PreferredCodec { get; init; } = PreferredVideoCodec.Any;

    public bool MarkWatchedVideos { get; init; }
    public bool Fullscreen { get; init; } = true;
    public bool AutoAdvanceNextVideo { get; init; } = true;
}
