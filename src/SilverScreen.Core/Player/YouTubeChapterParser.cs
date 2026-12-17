using System.Text.RegularExpressions;
using SilverScreen.Core.Common;

namespace SilverScreen.Core.Player;

/// <summary>
///     A chapter parsed from a YouTube video description.
/// </summary>
public readonly record struct VideoChapter(TimeSpan Start, string Title);

/// <summary>
///     Parses YouTube-style chapters from a video description.
/// </summary>
public static partial class YouTubeChapterParser
{
    // Matches a leading timestamp like: "0:00 Intro", "00:00 - Intro", "[0:00] Intro", "(0:00) Intro",
    // "• 0:00 Intro", "1. 0:00 Intro", or a range "0:00 - 1:30 Intro".
    [GeneratedRegex(
        @"^\s*(?:[\d]{1,3}[.)]\s*|[-•·*►▶]\s*)?[\[\(]?(?<ts>\d{1,2}:\d{2}(?::\d{2})?)[\]\)]?(?:\s*[-–—~to]+\s*[\[\(]?\d{1,2}:\d{2}(?::\d{2})?[\]\)]?)?\s*(?:[-–—:|•·]\s*)?(?<title>.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex LeadingTimestampRegex();

    // Matches a trailing timestamp like: "Intro - 0:00", "Intro (0:00)", "Intro [0:00]".
    [GeneratedRegex(
        @"^(?<title>.+?)\s*(?:[-–—:|•·]\s*)?[\[\(]?(?<ts>\d{1,2}:\d{2}(?::\d{2})?)[\]\)]?\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex TrailingTimestampRegex();

    public static IReadOnlyList<VideoChapter> ParseFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return [];

        var candidates = new List<VideoChapter>();
        var lines = description.AsSpan();

        while (!lines.IsEmpty)
        {
            var newlineIndex = lines.IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line;
            if (newlineIndex >= 0)
            {
                line = lines[..newlineIndex];
                lines = lines[(newlineIndex + 1)..];
                if (line.IsEmpty) continue;
            }
            else
            {
                line = lines;
                lines = [];
            }

            if (TryParseLine(line.ToString(), out var chapter))
                candidates.Add(chapter);
        }

        return ExtractBestChapterSequence(candidates);
    }

    private static bool TryParseLine(string line, out VideoChapter chapter)
    {
        chapter = default;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var leading = LeadingTimestampRegex().Match(line);
        if (leading.Success &&
            YouTubeRichText.TryParseTimestamp(leading.Groups["ts"].ValueSpan, out var start))
        {
            var title = CleanTitle(leading.Groups["title"].Value);
            chapter = new VideoChapter(start, title);
            return true;
        }

        var trailing = TrailingTimestampRegex().Match(line);
        if (trailing.Success &&
            YouTubeRichText.TryParseTimestamp(trailing.Groups["ts"].ValueSpan, out var trailingStart))
        {
            var title = CleanTitle(trailing.Groups["title"].Value);
            if (!string.IsNullOrWhiteSpace(title))
            {
                chapter = new VideoChapter(trailingStart, title);
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<VideoChapter> ExtractBestChapterSequence(List<VideoChapter> candidates)
    {
        if (candidates.Count < 2)
            return [];

        // YouTube chapters start at 0:00 and proceed in strictly ascending order.
        var startIndex = candidates.FindIndex(static c => c.Start == TimeSpan.Zero);
        if (startIndex < 0)
            return [];

        var sequence = new List<VideoChapter> { candidates[startIndex] };
        for (var i = startIndex + 1; i < candidates.Count; i++)
        {
            var next = candidates[i];
            if (next.Start > sequence[^1].Start)
                sequence.Add(next);
            else if (next.Start == TimeSpan.Zero && sequence.Count < 2)
                sequence[0] = next;
            else
                break;
        }

        return sequence.Count >= 2 ? sequence : [];
    }

    private static string CleanTitle(string raw)
    {
        return raw.Trim().Trim('-', '–', '—', ':', '|', '•', '·').Trim();
    }
}
