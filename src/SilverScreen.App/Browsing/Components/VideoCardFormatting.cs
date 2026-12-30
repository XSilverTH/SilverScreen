using System.Globalization;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Components;

internal static class VideoCardFormatting
{
    public static string FormatDuration(TimeSpan duration)
    {
        return TimeFormatting.FormatClockDuration(duration);
    }

    public static string FormatThumbnailBadge(VideoSummary video)
    {
        switch (video.BroadcastState)
        {
            case VideoBroadcastState.Live:
                return video.ConcurrentViewers is { } viewers and > 0
                    ? $"● LIVE · {PresentationFormatting.FormatCompactNumber(viewers)}"
                    : "● LIVE";
            case VideoBroadcastState.Upcoming:
                return video.ScheduledStartTime is { } start
                    ? start.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)
                    : "Upcoming";
        }

        var duration = video.Duration >= TimeSpan.FromSeconds(1) ? FormatDuration(video.Duration) : string.Empty;
        if (video.BroadcastState != VideoBroadcastState.Replay)
            return duration;

        return duration.Length == 0 ? "Replay" : duration;
    }

    public static string FormatScheduledStart(DateTimeOffset start)
    {
        return $"Scheduled for {start.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}";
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
        return viewCount switch
        {
            < 0 => string.Empty,
            1 => "1 view",
            _ => $"{PresentationFormatting.FormatCompactNumber(viewCount)} views"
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

    public static string FormatCardTooltip(VideoSummary video)
    {
        var lines = new List<string>(4)
        {
            video.Title,
            video.DisplayChannelName
        };

        switch (video.BroadcastState)
        {
            case VideoBroadcastState.Upcoming:
                lines.Add(video.ScheduledStartTime is { } start ? FormatScheduledStart(start) : "Upcoming");
                return string.Join("\n", lines);
            case VideoBroadcastState.Live:
                lines.Add(video.ConcurrentViewers is { } viewers and > 0
                    ? $"Live · {PresentationFormatting.FormatCompactNumber(viewers)}"
                    : "Live");
                return string.Join("\n", lines);
            case VideoBroadcastState.Replay:
                lines.Add("Replay");
                break;
        }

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