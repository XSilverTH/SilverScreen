namespace SilverScreen.Core.Common;

public static class TimeFormatting
{
    public static string FormatClockDuration(TimeSpan duration, bool clampNegative = false)
    {
        if (clampNegative)
        {
            var seconds = Math.Max(0, (long)Math.Floor(duration.TotalSeconds));
            duration = TimeSpan.FromSeconds(seconds);
        }

        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"
            : $"{duration.Minutes}:{duration.Seconds:D2}";
    }
}
