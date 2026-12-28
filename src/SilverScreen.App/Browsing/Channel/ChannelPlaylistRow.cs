using Adw;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Channel;

internal static class ChannelPlaylistRow
{
    private const int ThumbnailWidth = 96;
    private const int ThumbnailHeight = 54;
    private static readonly ILogger Logger = Log.ForContext(typeof(ChannelPlaylistRow));

    public static string? FormatItemCount(int? count)
    {
        return count switch
        {
            null => null,
            1 => "1 video",
            _ => $"{count:N0} videos"
        };
    }

    public static ActionRow Create(string title, string? subtitle)
    {
        var row = ActionRow.New();
        row.UseMarkup = false;
        row.Title = title;
        row.TitleLines = 2;
        row.SubtitleLines = 1;
        row.Activatable = row.Focusable = false;
        if (!string.IsNullOrWhiteSpace(subtitle))
            row.Subtitle = subtitle;
        return row;
    }

    public static void AddThumbnail(ActionRow row, string? url, string icon,
        IThumbnailService thumbnails, AsyncScope ui, CancellationToken ct)
    {
        var frame = Bin.New();
        frame.WidthRequest = ThumbnailWidth;
        frame.HeightRequest = ThumbnailHeight;
        frame.Valign = Align.Center;
        frame.MarginTop = 6;
        frame.MarginBottom = 6;
        frame.Overflow = Overflow.Hidden;
        frame.AddCssClass("playlist-dialog-thumb");

        var fallback = Image.NewFromIconName(icon);
        fallback.PixelSize = 22;
        fallback.Halign = Align.Center;
        fallback.Valign = Align.Center;
        fallback.AddCssClass("media-fallback-icon");

        if (string.IsNullOrWhiteSpace(url))
        {
            frame.Child = fallback;
            row.AddPrefix(frame);
            return;
        }

        var stack = Stack.New();
        stack.TransitionType = StackTransitionType.Crossfade;
        stack.TransitionDuration = 150;

        var skeleton = Bin.New();
        skeleton.AddCssClass("media-skeleton");
        skeleton.AddCssClass("media-skeleton-row-thumb");

        var picture = Picture.New();
        picture.CanShrink = true;
        picture.ContentFit = ContentFit.Cover;
        picture.WidthRequest = ThumbnailWidth;
        picture.HeightRequest = ThumbnailHeight;

        stack.AddNamed(skeleton, MediaStackState.Loading);
        stack.AddNamed(picture, MediaStackState.Picture);
        stack.AddNamed(fallback, MediaStackState.Fallback);
        stack.VisibleChildName = MediaStackState.Loading;

        frame.Child = stack;
        row.AddPrefix(frame);
        LoadThumbnailAsync(url, thumbnails, ui, stack, picture, ct).FireAndForget(Logger);
    }

    private static async Task LoadThumbnailAsync(string url, IThumbnailService thumbnails, AsyncScope ui,
        Stack stack, Picture picture, CancellationToken ct)
    {
        using var texture = await ImagePixbufLoader
            .LoadTextureAsync(thumbnails, url, ThumbnailWidth * 2, ThumbnailHeight * 2, ct)
            .ConfigureAwait(false);
        await ui.InvokeAsync(() =>
        {
            if (texture is not null)
            {
                picture.SetPaintable(texture);
                stack.VisibleChildName = MediaStackState.Picture;
            }
            else
            {
                stack.VisibleChildName = MediaStackState.Fallback;
            }
        }, ct).ConfigureAwait(false);
    }
}