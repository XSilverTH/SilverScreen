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
    private const int ThumbnailWidth = 80;
    private const int ThumbnailHeight = 45;
    private static readonly ILogger Logger = Log.ForContext(typeof(ChannelPlaylistRow));

    public static string? FormatItemCount(int? count) => count switch
    {
        null => null,
        1 => "1 video",
        _ => $"{count:N0} videos"
    };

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
        var fallback = Image.NewFromIconName(icon);
        fallback.PixelSize = 24;
        fallback.WidthRequest = ThumbnailWidth;
        fallback.HeightRequest = ThumbnailHeight;
        fallback.AddCssClass("dim-label");
        if (string.IsNullOrWhiteSpace(url))
        {
            fallback.Valign = Align.Center;
            row.AddPrefix(fallback);
            return;
        }

        var stack = Stack.New();
        stack.Valign = Align.Center;
        var picture = Picture.New();
        picture.CanShrink = true;
        picture.ContentFit = ContentFit.Cover;
        stack.AddChild(fallback);
        stack.AddChild(picture);
        stack.VisibleChild = fallback;
        row.AddPrefix(stack);
        LoadThumbnailAsync(url, thumbnails, ui, stack, picture, ct).FireAndForget(Logger);
    }

    private static async Task LoadThumbnailAsync(string url, IThumbnailService thumbnails, AsyncScope ui,
        Stack stack, Picture picture, CancellationToken ct)
    {
        using var texture = await ImagePixbufLoader.LoadTextureAsync(thumbnails, url, ThumbnailWidth, ThumbnailHeight, ct)
            .ConfigureAwait(false);
        if (texture is not null)
            await ui.InvokeAsync(() =>
            {
                picture.SetPaintable(texture);
                stack.VisibleChild = picture;
            }, ct).ConfigureAwait(false);
    }
}
