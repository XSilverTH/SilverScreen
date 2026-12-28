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

    public static string FormatCompactNumber(long value)
    {
        return value switch
        {
            >= 1_000_000_000 => $"{FormatCompactDecimal(value, 1_000_000_000)}B",
            >= 1_000_000 => $"{FormatCompactDecimal(value, 1_000_000)}M",
            >= 1_000 => $"{FormatCompactDecimal(value, 1_000)}K",
            _ => value.ToString("N0", CultureInfo.CurrentCulture)
        };
    }

    private static string FormatCompactDecimal(long value, long divisor)
    {
        var scaled = Math.Floor(value * 10.0 / divisor) / 10.0;
        return scaled.ToString("0.#", CultureInfo.CurrentCulture);
    }
}