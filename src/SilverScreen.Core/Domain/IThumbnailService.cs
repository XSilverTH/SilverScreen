namespace SilverScreen.Core.Domain;

public interface IThumbnailService
{
    Task<ThumbnailResult?> GetThumbnailAsync(VideoSummary video, CancellationToken cancellationToken = default);

    Task<ThumbnailResult?> GetThumbnailAsync(string thumbnailUrl, CancellationToken cancellationToken = default);

    /// <summary>Best-effort background prefetch of thumbnail URLs into the local cache.</summary>
    void Prefetch(IReadOnlyList<string> thumbnailUrls)
    {
    }
}

public sealed record ThumbnailResult(string LocalPath, bool WasCacheHit);