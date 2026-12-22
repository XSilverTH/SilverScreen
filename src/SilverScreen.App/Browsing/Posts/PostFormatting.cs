using System.Globalization;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Player.RichText;

namespace SilverScreen.Browsing.Posts;

internal static class PostFormatting
{
    public const int CollapseCharThreshold = 420;
    public const int CollapseLineThreshold = 7;

    public static string FormatCompactCount(long? count)
    {
        if (count is not { } value || value <= 0)
            return string.Empty;

        return value switch
        {
            >= 1_000_000_000 => $"{FormatCompactDecimal(value, 1_000_000_000)}B",
            >= 1_000_000 => $"{FormatCompactDecimal(value, 1_000_000)}M",
            >= 1_000 => $"{FormatCompactDecimal(value, 1_000)}K",
            _ => value.ToString("N0", CultureInfo.CurrentCulture)
        };
    }

    public static string FormatPublishedLine(YouTubePost post)
    {
        var published = post.PublishedText.Trim();
        if (string.IsNullOrWhiteSpace(published))
            return post.IsEdited ? "Edited" : string.Empty;

        if (post.IsEdited && !published.Contains("edited", StringComparison.OrdinalIgnoreCase))
            return $"{published} (edited)";

        return published;
    }

    public static string FormatVotesLine(long? totalVotes, string? totalVotesText)
    {
        if (!string.IsNullOrWhiteSpace(totalVotesText))
            return totalVotesText.Trim();

        if (totalVotes is not { } count || count < 0)
            return string.Empty;

        return count == 1
            ? "1 vote"
            : $"{FormatCompactCount(count)} votes";
    }

    public static string FormatPercentage(double? ratio, string? percentageText)
    {
        if (!string.IsNullOrWhiteSpace(percentageText))
            return percentageText.Trim();

        if (ratio is { } r)
        {
            var clamped = Math.Clamp(r, 0.0, 1.0);
            return $"{Math.Round(clamped * 100.0):0}%";
        }

        return string.Empty;
    }

    public static bool ShouldCollapseBody(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        if (text.Length > CollapseCharThreshold)
            return true;

        var newlines = 0;
        foreach (var ch in text)
        {
            if (ch == '\n' && ++newlines >= CollapseLineThreshold)
                return true;
        }

        return false;
    }

    public static string BuildCollapsedPreview(string text)
    {
        var lines = text.Split('\n');
        var collected = new List<string>(CollapseLineThreshold);
        var charCount = 0;
        foreach (var line in lines)
        {
            if (collected.Count >= CollapseLineThreshold - 1)
                break;

            if (charCount + line.Length > CollapseCharThreshold - 40 && collected.Count > 0)
                break;

            if (line.Length > CollapseCharThreshold - 40)
            {
                var cut = FindWordBoundary(line, CollapseCharThreshold - 40);
                collected.Add(line[..cut].TrimEnd() + "…");
                return string.Join('\n', collected);
            }

            collected.Add(line);
            charCount += line.Length + 1;
        }

        return string.Join('\n', collected).TrimEnd() + "…";
    }

    public static string BuildBodyMarkup(YouTubePost post, bool collapsed)
    {
        if (string.IsNullOrWhiteSpace(post.Text))
            return string.Empty;

        if (collapsed && ShouldCollapseBody(post.Text))
            return RichLabelMarkup.Build(BuildCollapsedPreview(post.Text));

        return RichLabelMarkup.BuildPost(
            post.Text,
            post.TextRuns.Count > 0 ? (IReadOnlyList<YouTubePostTextRun>)post.TextRuns : null);
    }

    public static bool LooksLikeAnimatedImage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        return url.Contains(".gif", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("-rw", StringComparison.OrdinalIgnoreCase) &&
               url.Contains("gif", StringComparison.OrdinalIgnoreCase);
    }

    private static int FindWordBoundary(string text, int maxLength)
    {
        var limit = Math.Min(maxLength, text.Length);
        var lastSpace = text.LastIndexOf(' ', limit - 1);
        return lastSpace > limit / 2 ? lastSpace : limit;
    }

    private static string FormatCompactDecimal(long value, long divisor)
    {
        var scaled = Math.Floor(value * 10.0 / divisor) / 10.0;
        return scaled.ToString("0.#", CultureInfo.CurrentCulture);
    }
}
