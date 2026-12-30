using Gdk;
using GdkPixbuf;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;

namespace SilverScreen.Common;

internal static class ImagePixbufLoader
{
    private static readonly int DefaultMaxConcurrentDecodes = Math.Clamp(Environment.ProcessorCount / 2, 4, 6);

    private static readonly SemaphoreSlim DefaultDecodeSemaphore =
        new(DefaultMaxConcurrentDecodes, DefaultMaxConcurrentDecodes);

    private static async Task<Pixbuf?> DecodeAsync(
        string path,
        int width,
        int height,
        SemaphoreSlim? decodeSemaphore = null,
        CancellationToken cancellationToken = default)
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

    public static Task<Texture?> LoadTextureAsync(
        IThumbnailService thumbnailService,
        string? url,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        return LoadTextureAsync(thumbnailService, url, width, height, null, cancellationToken);
    }

    public static async Task<Texture?> LoadTextureAsync(
        IThumbnailService thumbnailService,
        string? url,
        int width,
        int height,
        SemaphoreSlim? decodeSemaphore,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var result = await thumbnailService.GetThumbnailAsync(url, cancellationToken).ConfigureAwait(false);
        if (result is null || cancellationToken.IsCancellationRequested || !File.Exists(result.LocalPath))
            return null;

        return await DecodeTextureFromFileAsync(result.LocalPath, width, height, decodeSemaphore, cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task<Texture?> LoadVideoThumbnailTextureAsync(
        IThumbnailService thumbnailService,
        VideoSummary video,
        int width,
        int height,
        ILibraryService? libraryService = null,
        CancellationToken cancellationToken = default)
    {
        string? localPath = null;
        if (libraryService?.TryGetThumbnailPath(video.Id) is { } offlineThumb && File.Exists(offlineThumb))
        {
            localPath = offlineThumb;
        }
        else if (!string.IsNullOrWhiteSpace(video.ThumbnailUrl))
        {
            var result = await thumbnailService.GetThumbnailAsync(video, cancellationToken).ConfigureAwait(false);
            if (result is not null && File.Exists(result.LocalPath))
                localPath = result.LocalPath;
        }

        if (localPath is null || cancellationToken.IsCancellationRequested)
            return null;

        return await DecodeTextureFromFileAsync(localPath, width, height, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public static Task<Texture?> DecodeTextureFromFileAsync(
        string localPath,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        return DecodeTextureFromFileAsync(localPath, width, height, null, cancellationToken);
    }

    private static async Task<Texture?> DecodeTextureFromFileAsync(
        string localPath,
        int width,
        int height,
        SemaphoreSlim? decodeSemaphore,
        CancellationToken cancellationToken = default)
    {
        using var pixbuf = await DecodeAsync(localPath, width, height, decodeSemaphore, cancellationToken)
            .ConfigureAwait(false);
        if (pixbuf is null || cancellationToken.IsCancellationRequested)
            return null;

        return Texture.NewForPixbuf(pixbuf);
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