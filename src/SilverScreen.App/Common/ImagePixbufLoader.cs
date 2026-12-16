using GdkPixbuf;

namespace SilverScreen.Common;

internal static class ImagePixbufLoader
{
    public static async Task<Pixbuf?> DecodeAsync(
        string path,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        SemaphoreSlim? decodeSemaphore = null)
    {
        var acquired = false;
        try
        {
            if (decodeSemaphore is null)
                return await Task.Run(
                        () => Pixbuf.NewFromFileAtScale(path, width, height, true),
                        cancellationToken)
                    .ConfigureAwait(false);
            await decodeSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            return await Task.Run(
                    () => Pixbuf.NewFromFileAtScale(path, width, height, true),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
                decodeSemaphore!.Release();
        }
    }
}