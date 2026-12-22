using System.Globalization;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Components;

internal static class VideoCardFormatting
{
    public static string FormatDuration(TimeSpan duration)
    {
        return TimeFormatting.FormatClockDuration(duration);
    }

    public static string FormatUploadAge(DateOnly uploadDate, DateOnly today)
    {
        var elapsedDays = Math.Max(0, today.DayNumber - uploadDate.DayNumber);
        return elapsedDays switch
        {
            0 => "Today",
            1 => "1 day ago",
            < 7 => $"{elapsedDays} days ago",
            < 30 => FormatWholeUnits(elapsedDays / 7, "week"),
            < 365 => FormatWholeUnits(elapsedDays / 30, "month"),
            _ => FormatWholeUnits(elapsedDays / 365, "year")
        };
    }

    public static string FormatUploadAge(DateTimeOffset publishedAt, DateTimeOffset now)
    {
        var elapsed = now - publishedAt;
        if (elapsed <= TimeSpan.Zero || elapsed < TimeSpan.FromMinutes(1)) return "Just now";
        if (elapsed < TimeSpan.FromHours(1)) return FormatWholeUnits((int)elapsed.TotalMinutes, "minute");
        if (elapsed < TimeSpan.FromDays(1)) return FormatWholeUnits((int)elapsed.TotalHours, "hour");
        return FormatUploadAge(DateOnly.FromDateTime(publishedAt.LocalDateTime),
            DateOnly.FromDateTime(now.LocalDateTime));
    }

    private static string FormatWholeUnits(int count, string unit)
    {
        return count == 1 ? $"1 {unit} ago" : $"{count} {unit}s ago";
    }

    public static string FormatViewCount(long viewCount)
    {
        if (viewCount < 0)
            return string.Empty;

        return viewCount switch
        {
            >= 1_000_000_000 => $"{FormatCompactDecimal(viewCount, 1_000_000_000)}B views",
            >= 1_000_000 => $"{FormatCompactDecimal(viewCount, 1_000_000)}M views",
            >= 1_000 => $"{FormatCompactDecimal(viewCount, 1_000)}K views",
            1 => "1 view",
            _ => $"{viewCount.ToString("N0", CultureInfo.CurrentCulture)} views"
        };
    }

    public static string FormatExactViewCount(long viewCount)
    {
        if (viewCount < 0)
            return string.Empty;

        return viewCount == 1
            ? "1 view"
            : $"{viewCount.ToString("N0", CultureInfo.CurrentCulture)} views";
    }

    private static string FormatCompactDecimal(long value, long divisor)
    {
        var scaled = Math.Floor(value * 10.0 / divisor) / 10.0;
        return scaled.ToString("0.#", CultureInfo.CurrentCulture);
    }

    public static string FormatCardTooltip(VideoSummary video)
    {
        var lines = new List<string>(4)
        {
            video.Title,
            video.DisplayChannelName
        };

        if (video.ViewCount is { } views and >= 0)
            lines.Add(FormatExactViewCount(views));

        var publishedText = video.PublishedAt is { } pub
            ? pub.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture)
            : video.ApproximateUploadDate is { } upload
                ? upload.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)
                : null;
        if (!string.IsNullOrWhiteSpace(publishedText))
            lines.Add($"Published: {publishedText}");

        return string.Join("\n", lines);
    }
}