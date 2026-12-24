using YoutubeAPI.Models.Common;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>Selects appropriately sized thumbnail URLs for UI presentation.</summary>
public static class ThumbnailResolutionSelector
{
    private const int AcceptableMinCardWidth = 320;
    private const int PreferredMinCardWidth = 480;
    private const int PreferredMaxCardWidth = 640;

    public static string SelectCardThumbnail(IReadOnlyList<Thumbnail>? thumbnails)
    {
        if (thumbnails is null || thumbnails.Count == 0) return string.Empty;

        var selected =
            SelectByWidth(thumbnails, PreferredMinCardWidth, PreferredMaxCardWidth, preferLargest: false) ??
            SelectByWidth(thumbnails, AcceptableMinCardWidth, PreferredMinCardWidth - 1, preferLargest: true) ??
            SelectByWidth(thumbnails, AcceptableMinCardWidth, int.MaxValue, preferLargest: false) ??
            SelectLargestImage(thumbnails);
        return selected?.Url.ToString() ?? string.Empty;
    }

    public static string? SelectAvatarThumbnail(IReadOnlyList<Thumbnail>? thumbnails)
    {
        if (thumbnails is null || thumbnails.Count == 0) return null;

        var selected =
            SelectByWidth(thumbnails, 80, 200, preferLargest: false) ??
            SelectByWidth(thumbnails, 80, int.MaxValue, preferLargest: false) ??
            thumbnails[0];
        return selected.Url.ToString();
    }

    public static string? SelectBannerThumbnail(IReadOnlyList<Thumbnail>? banners)
    {
        if (banners is null || banners.Count == 0) return null;

        var selected =
            SelectByWidth(banners, 1060, 1800, preferLargest: false) ??
            SelectByWidth(banners, 1060, int.MaxValue, preferLargest: false) ??
            SelectLargestImage(banners);
        return selected?.Url.ToString();
    }

    public static Thumbnail? SelectPostDisplayImage(IReadOnlyList<Thumbnail>? images)
    {
        if (images is null || images.Count == 0) return null;

        return SelectByWidth(images, 640, 1280, preferLargest: true) ??
               SelectByWidth(images, 640, int.MaxValue, preferLargest: false) ??
               SelectLargestImage(images);
    }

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

    private static Thumbnail? SelectByWidth(
        IReadOnlyList<Thumbnail> items,
        int minWidth,
        int maxWidth,
        bool preferLargest)
    {
        Thumbnail? best = null;
        foreach (var item in items)
        {
            if (item.Width < minWidth || item.Width > maxWidth) continue;
            if (best is null || (preferLargest ? item.Width > best.Width : item.Width < best.Width))
                best = item;
        }

        return best;
    }
}
