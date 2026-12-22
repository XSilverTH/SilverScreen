using Gdk;
using GdkPixbuf;

namespace SilverScreen.Common;

internal static class ImagePixbufLoader
{
    private static readonly int DefaultMaxConcurrentDecodes = Math.Clamp(Environment.ProcessorCount / 2, 4, 6);

    private static readonly SemaphoreSlim DefaultDecodeSemaphore =
        new(DefaultMaxConcurrentDecodes, DefaultMaxConcurrentDecodes);

    public static async Task<Pixbuf?> DecodeAsync(
        string path,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        SemaphoreSlim? decodeSemaphore = null)
    {
        var semaphore = decodeSemaphore ?? DefaultDecodeSemaphore;
        var acquired = false;
        try
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            return await Task.Run(
                    () => Pixbuf.NewFromFileAtScale(path, width, height, true),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
                semaphore.Release();
        }
    }

    public static long EstimateTextureBytes(Paintable? paintable)
    {
        if (paintable is not Texture texture)
            return 0;

        var width = texture.GetWidth();
        var height = texture.GetHeight();
        return width > 0 && height > 0 ? (long)width * height * 4L : 0;
    }
}