using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Player.RichText;
using AnimatedImage = Giral.Controls.AnimatedImage;

namespace SilverScreen.Browsing.Posts;

internal static class PostMediaLoader
{
    private static readonly ILogger Logger = Log.ForContext(typeof(PostMediaLoader));

    public static async Task LoadIntoStackAsync(
        IThumbnailService thumbnails,
        string url,
        string? fallbackUrl,
        Stack stack,
        Picture picture,
        int decodeWidth,
        int decodeHeight,
        bool allowAnimation,
        Func<bool> isAlive,
        Action<Action> postToUi,
        Action<Texture> trackTexture,
        Action<AnimatedImage> trackAnimation,
        CancellationToken ct)
    {
        try
        {
            var cached = await thumbnails.GetThumbnailAsync(url, ct).ConfigureAwait(false);
            if (cached is null && !string.IsNullOrWhiteSpace(fallbackUrl) &&
                !string.Equals(url, fallbackUrl, StringComparison.Ordinal))
                cached = await thumbnails.GetThumbnailAsync(fallbackUrl, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || !isAlive())
                return;

            if (cached is null)
            {
                postToUi(() =>
                {
                    if (isAlive() && !ct.IsCancellationRequested)
                        stack.VisibleChildName = MediaStackState.Fallback;
                });
                return;
            }

            if (allowAnimation &&
                (PostFormatting.LooksLikeAnimatedImage(url) ||
                 cached.LocalPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)))
            {
                postToUi(() =>
                    LoadAnimatedOrStaticAsync(cached.LocalPath, stack, picture, decodeWidth, decodeHeight,
                        isAlive, postToUi, trackTexture, trackAnimation, ct).FireAndForget(Logger));
                return;
            }

            await DecodeAndApplyStaticAsync(cached.LocalPath, stack, picture, decodeWidth, decodeHeight,
                isAlive, postToUi, trackTexture, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to load post image");
            postToUi(() =>
            {
                if (isAlive() && !ct.IsCancellationRequested)
                    stack.VisibleChildName = MediaStackState.Fallback;
            });
        }
    }

    private static async Task LoadAnimatedOrStaticAsync(
        string localPath,
        Stack stack,
        Picture picture,
        int decodeWidth,
        int decodeHeight,
        Func<bool> isAlive,
        Action<Action> postToUi,
        Action<Texture> trackTexture,
        Action<AnimatedImage> trackAnimation,
        CancellationToken ct)
    {
        if (!isAlive() || ct.IsCancellationRequested)
            return;

        try
        {
            var animation = new AnimatedImage(picture);
            trackAnimation(animation);
            await animation.LoadAsync(localPath, ct);
            if (isAlive() && !ct.IsCancellationRequested)
                stack.VisibleChildName = MediaStackState.Picture;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Animated post image failed; falling back to static decode");
            await DecodeAndApplyStaticAsync(localPath, stack, picture, decodeWidth, decodeHeight,
                isAlive, postToUi, trackTexture, ct).ConfigureAwait(false);
        }
    }

    private static async Task DecodeAndApplyStaticAsync(
        string localPath,
        Stack stack,
        Picture picture,
        int decodeWidth,
        int decodeHeight,
        Func<bool> isAlive,
        Action<Action> postToUi,
        Action<Texture> trackTexture,
        CancellationToken ct)
    {
        var texture = await ImagePixbufLoader
            .DecodeTextureFromFileAsync(localPath, decodeWidth, decodeHeight, ct)
            .ConfigureAwait(false);
        postToUi(() =>
        {
            if (!isAlive() || ct.IsCancellationRequested)
            {
                texture?.Dispose();
                return;
            }

            if (texture is null)
            {
                stack.VisibleChildName = MediaStackState.Fallback;
                return;
            }

            trackTexture(texture);
            picture.SetPaintable(texture);
            stack.VisibleChildName = MediaStackState.Picture;
        });
    }
}

internal static class PostFormatting
{
    public const int CollapseCharThreshold = 420;
    public const int CollapseLineThreshold = 7;

    public static string FormatCompactCount(long? count) =>
        count is { } value and > 0 ? PresentationFormatting.FormatCompactNumber(value) : string.Empty;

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
}
