using System.Globalization;

namespace SilverScreen.Common;

internal static class PresentationFormatting
{
    public static string FormatCompactDuration(TimeSpan duration)
    {
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes:00}m"
            : duration.TotalMinutes >= 1
                ? $"{(int)duration.TotalMinutes}m"
                : $"{duration.Seconds}s";
    }

    public static string FormatCount(long value)
    {
        return value.ToString("N0", CultureInfo.CurrentCulture);
    }
}