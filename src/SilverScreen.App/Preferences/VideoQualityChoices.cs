using SilverScreen.Core.Preferences;

namespace SilverScreen.Preferences;

internal static class VideoQualityChoices
{
    private static readonly VideoQuality[] Values = VideoQualities.All.ToArray();

    public static string[] Labels => Values.Select(static quality => quality.ToPersistedString()).ToArray();

    public static int IndexOf(VideoQuality quality)
    {
        return Array.IndexOf(Values, quality);
    }

    public static VideoQuality FromIndex(uint index)
    {
        return index < Values.Length ? Values[(int)index] : VideoQuality.Best;
    }
}