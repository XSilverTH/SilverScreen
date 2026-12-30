using System.Collections.Concurrent;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;

namespace SilverScreen.Tests.Player;

internal sealed class FakeMediaResolver : IYouTubeMediaResolver
{
    private readonly ConcurrentDictionary<string, ResolvedMedia> _byId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ResolvedMedia> _forceRefreshById = new(StringComparer.Ordinal);

    public ConcurrentQueue<(string VideoId, string? Quality, bool ForceRefresh, string? PreferredAudioTrack)>
        ResolveCalls { get; } = [];

    public ConcurrentQueue<(string VideoId, string? Quality, string? PreferredAudioTrack)> StockResolveCalls { get; } =
        [];

    public ConcurrentQueue<string[]> PreloadCalls { get; } = [];
    public ConcurrentQueue<string> InvalidatedIds { get; } = [];
    public TaskCompletionSource? ResolutionStarted { get; init; }
    public TaskCompletionSource<YouTubeMediaResolutionResult>? ResolutionGate { get; init; }
    public ResolvedMedia? StockMedia { get; set; }
    public Dictionary<string, YouTubeVideoDetails> VideoDetails { get; } = new(StringComparer.Ordinal);

    public async Task<YouTubeMediaResolutionResult> ResolveMediaAsync(
        string videoId,
        string? preferredQuality = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default,
        string? preferredAudioTrack = null)
    {
        ResolveCalls.Enqueue((videoId, preferredQuality, forceRefresh, preferredAudioTrack));
        if (ResolutionGate is not null)
        {
            ResolutionStarted!.TrySetResult();
            return await ResolutionGate.Task.WaitAsync(cancellationToken);
        }

        if (forceRefresh && _forceRefreshById.TryGetValue(videoId, out var forced))
            return new YouTubeMediaResolutionResult.Success(forced);

        if (_byId.TryGetValue(videoId, out var media))
            return new YouTubeMediaResolutionResult.Success(media);

        var fallback = new ResolvedMedia(
            $"https://cdn.example.com/{videoId}.webm",
            null,
            preferredQuality ?? "Best",
            DateTimeOffset.UtcNow.AddHours(6),
            null);
        return new YouTubeMediaResolutionResult.Success(fallback);
    }

    public Task<YouTubeMediaResolutionResult> ResolveStockMediaAsync(
        string videoId,
        string? preferredQuality = null,
        CancellationToken cancellationToken = default,
        string? preferredAudioTrack = null)
    {
        StockResolveCalls.Enqueue((videoId, preferredQuality, preferredAudioTrack));
        return Task.FromResult<YouTubeMediaResolutionResult>(StockMedia is { } media
            ? new YouTubeMediaResolutionResult.Success(media)
            : new YouTubeMediaResolutionResult.Failure("Stock media is unavailable."));
    }

    public Task<YouTubeVideoDetailsResult> GetVideoDetailsAsync(
        string videoId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(VideoDetails.TryGetValue(videoId, out var details)
            ? new YouTubeVideoDetailsResult(details, true, string.Empty)
            : new YouTubeVideoDetailsResult(null, false, "Unavailable"));
    }

    public Task<IReadOnlyList<string>> GetQualityTracksAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<string>>(["1080p", "720p"]);
    }

    public void PreloadUpcoming(IReadOnlyList<string> videoIds, int maxCount = 3)
    {
        PreloadCalls.Enqueue([.. videoIds.Take(maxCount)]);
    }

    public void Invalidate(string videoId)
    {
        InvalidatedIds.Enqueue(videoId);
    }

    public void SetMedia(string videoId, ResolvedMedia media)
    {
        _byId[videoId] = media;
    }

    public void SetForceRefreshMedia(string videoId, ResolvedMedia media)
    {
        _forceRefreshById[videoId] = media;
    }
}