using YoutubeAPI.Models.Common;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>
///     Selects appropriately sized thumbnail URLs for UI presentation, avoiding excessive bandwidth and memory
///     consumption.
/// </summary>
public static class ThumbnailResolutionSelector
{
    // A video card in SilverScreen is 310 px wide by 189 px tall.
    // For HiDPI (1.5x-2x) displays, crisp visuals without excessive memory or bandwidth consumption require 480px-640px.
    private const int AcceptableMinCardWidth = 320;
    private const int PreferredMinCardWidth = 480;
    private const int PreferredMaxCardWidth = 640;

    /// <summary>
    ///     Selects a thumbnail that matches the video card display size rather than blindly picking the 1080p/4k variant.
    ///     Prefers crisp variants in the ~480px-640px range for HiDPI sharpness, falling back gracefully to 320p or higher
    ///     resolutions.
    /// </summary>
    public static string SelectCardThumbnail(IReadOnlyList<Thumbnail>? thumbnails)
    {
        if (thumbnails == null || thumbnails.Count == 0) return string.Empty;

        // 1. Prioritize candidates within the preferred crisp range [480px .. 640px] (e.g. 480p hqdefault, 640p sddefault).
        // Pick the smallest within this range to avoid downloading larger than necessary while preserving sharpness.
        Thumbnail? best = null;
        foreach (var t in thumbnails)
        {
            if (t.Width is < PreferredMinCardWidth or > PreferredMaxCardWidth) continue;
            if (best is null || t.Width < best.Width)
                best = t;
        }

        if (best is not null) return best.Url.ToString();

        // 2. If none in [480..640], fall back to candidates in [320..480) (e.g. 320p mqdefault).
        // Prefer the highest resolution within this lower range to get as close to preferred sharpness as possible.
        foreach (var t in thumbnails)
        {
            if (t.Width is < AcceptableMinCardWidth or >= PreferredMinCardWidth) continue;
            if (best is null || t.Width > best.Width)
                best = t;
        }

        if (best is not null) return best.Url.ToString();

        // 3. If none in [320..640], find the closest thumbnail with width >= 320 (e.g. 720p instead of 1080p).
        foreach (var t in thumbnails)
        {
            if (t.Width < AcceptableMinCardWidth) continue;
            if (best is null || t.Width < best.Width)
                best = t;
        }

        if (best is not null) return best.Url.ToString();

        // 4. Fallback: pick largest available if all are under 320px
        return thumbnails.OrderBy(t => (long)t.Width * t.Height).LastOrDefault()?.Url.ToString() ?? string.Empty;
    }

    /// <summary>
    ///     Selects an avatar thumbnail appropriate for small circular badges (56-80px).
    /// </summary>
    public static string? SelectAvatarThumbnail(IReadOnlyList<Thumbnail>? thumbnails)
    {
        if (thumbnails == null || thumbnails.Count == 0) return null;

        Thumbnail? best = null;
        foreach (var t in thumbnails)
        {
            if (t.Width is < 80 or > 200) continue;
            if (best is null || t.Width < best.Width)
                best = t;
        }

        if (best is not null) return best.Url.ToString();

        foreach (var t in thumbnails)
        {
            if (t.Width < 80) continue;
            if (best is null || t.Width < best.Width)
                best = t;
        }

        if (best is not null) return best.Url.ToString();

        return thumbnails.Count > 0
            ? thumbnails[0].Url.ToString()
            : null;
    }

    /// <summary>
    ///     Selects a wide channel banner image suitable for crisp desktop rendering (~1060px-1707px).
    /// </summary>
    public static string? SelectBannerThumbnail(IReadOnlyList<Thumbnail>? banners)
    {
        if (banners == null || banners.Count == 0) return null;

        Thumbnail? best = null;
        foreach (var b in banners)
        {
            if (b.Width is < 1060 or > 1800) continue;
            if (best is null || b.Width < best.Width)
                best = b;
        }

        if (best is not null) return best.Url.ToString();

        foreach (var b in banners)
        {
            if (b.Width < 1060) continue;
            if (best is null || b.Width < best.Width)
                best = b;
        }

        return best is not null
            ? best.Url.ToString()
            : banners.OrderBy(b => (long)b.Width * b.Height).LastOrDefault()?.Url.ToString();
    }

    /// <summary>
    ///     Selects a crisp image variant for inline post attachment cards (~640px-1200px wide).
    /// </summary>
    public static Thumbnail? SelectPostDisplayImage(IReadOnlyList<Thumbnail>? images)
    {
        if (images is null || images.Count == 0)
            return null;

        Thumbnail? best = null;
        foreach (var image in images)
        {
            if (image.Width is < 640 or > 1280) continue;
            if (best is null || image.Width > best.Width)
                best = image;
        }

        if (best is not null)
            return best;

        foreach (var image in images)
        {
            if (image.Width < 640) continue;
            if (best is null || image.Width < best.Width)
                best = image;
        }

        return best ?? images.OrderBy(i => (long)i.Width * i.Height).LastOrDefault();
    }

    /// <summary>
    ///     Selects the highest-resolution image variant available for full-screen lightbox viewing.
    /// </summary>
    public static Thumbnail? SelectLargestImage(IReadOnlyList<Thumbnail>? images)
    {
        if (images is null || images.Count == 0)
            return null;

        Thumbnail? best = null;
        long bestArea = -1;
        foreach (var image in images)
        {
            var area = (long)image.Width * image.Height;
            if (best is null || area > bestArea || (area == bestArea && image.Width > best.Width))
            {
                best = image;
                bestArea = area;
            }
        }

        return best;
    }
}