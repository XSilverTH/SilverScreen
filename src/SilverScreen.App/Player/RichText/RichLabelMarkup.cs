using System.Security;
using System.Text;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;

namespace SilverScreen.Player.RichText;

/// <summary>
///     Turns parsed rich-text segments into Pango markup for Gtk.Labels, so
///     timestamps, links, hashtags, and mentions render as clickable links.
/// </summary>
internal static class RichLabelMarkup
{
    public const string SeekScheme = "seek:";
    public const string HashtagScheme = "hashtag:";

    public static string Build(string? text)
    {
        return string.IsNullOrEmpty(text) ? string.Empty : Build(YouTubeRichText.Parse(text));
    }

    public static string BuildPost(string? text, IReadOnlyList<YouTubePostTextRun>? runs)
    {
        if (runs is null || runs.Count == 0)
            return Build(text);

        var builder = new StringBuilder();
        foreach (var run in runs)
        {
            if (string.IsNullOrEmpty(run.Text))
                continue;

            var href = ResolveRunHref(run);
            if (href is null)
            {
                AppendSegments(builder, YouTubeRichText.Parse(run.Text));
                continue;
            }

            builder.Append("<a href=\"");
            builder.Append(SecurityElement.Escape(href));
            builder.Append("\">");
            builder.Append(SecurityElement.Escape(run.Text));
            builder.Append("</a>");
        }

        return builder.ToString();
    }

    private static string? ResolveRunHref(YouTubePostTextRun run)
    {
        if (!string.IsNullOrWhiteSpace(run.VideoId))
            return $"https://www.youtube.com/watch?v={Uri.EscapeDataString(run.VideoId)}";
        if (!string.IsNullOrWhiteSpace(run.ChannelId))
            return $"https://www.youtube.com/channel/{Uri.EscapeDataString(run.ChannelId)}";
        if (run.IsHashtag)
        {
            var tag = run.Text.Trim().TrimStart('#');
            if (!string.IsNullOrEmpty(tag))
                return $"{HashtagScheme}{tag}";
        }

        return string.IsNullOrWhiteSpace(run.Url) ? null : run.Url;
    }

    private static string Build(IReadOnlyList<YouTubeRichTextSegment> segments)
    {
        if (segments.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();
        AppendSegments(builder, segments);
        return builder.ToString();
    }

    internal static string ResolveHref(YouTubeRichTextToken token)
    {
        return token.Kind switch
        {
            YouTubeRichTextKind.Url => token.Value,
            YouTubeRichTextKind.Timestamp =>
                $"{SeekScheme}{(long)token.Timestamp.GetValueOrDefault().TotalSeconds}",
            YouTubeRichTextKind.Hashtag => $"{HashtagScheme}{token.Value}",
            YouTubeRichTextKind.Mention => "https://www.youtube.com/@" + token.Value,
            _ => token.Value
        };
    }

    private static void AppendSegments(StringBuilder builder, IReadOnlyList<YouTubeRichTextSegment> segments)
    {
        foreach (var segment in segments)
        {
            if (segment.Link is null)
            {
                builder.Append(SecurityElement.Escape(segment.Text));
                continue;
            }

            var href = ResolveHref(segment.Link);
            builder.Append("<a href=\"");
            builder.Append(SecurityElement.Escape(href));
            builder.Append("\">");
            builder.Append(SecurityElement.Escape(segment.Text));
            builder.Append("</a>");
        }
    }
}