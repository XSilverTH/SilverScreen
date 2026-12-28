using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using SilverScreen.Core.Player;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Infrastructure.Player;

/// <summary>
///     Fetches skip segments from sponsor.ajay.app with LRU caching, TTL negative caching, and singleflight deduplication.
/// </summary>
public sealed class SponsorBlockService : ISponsorBlockService, IDisposable
{
    internal const int MaxCachedRequests = 100;
    private const string SkipSegmentsEndpoint = "https://sponsor.ajay.app/api/skipSegments";

    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly ILogger Logger = Log.ForContext<SponsorBlockService>();
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly BoundedLruCache<string, IReadOnlyList<SponsorBlockSegment>> _cache;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _disposeHttpClient;
    private readonly HttpClient _httpClient;

    private readonly SingleflightGroup<string, IReadOnlyList<SponsorBlockSegment>> _inFlight =
        new(StringComparer.Ordinal);

    public SponsorBlockService(IHttpClientFactory httpClientFactory)
        : this(
            (httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory)))
                .CreateClient(HttpClientNames.SponsorBlock),
            true)
    {
    }

    public SponsorBlockService(HttpClient httpClient, bool disposeHttpClient = false, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _disposeHttpClient = disposeHttpClient;
        _cache = new BoundedLruCache<string, IReadOnlyList<SponsorBlockSegment>>(
            MaxCachedRequests, StringComparer.Ordinal, timeProvider);
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        if (_disposeHttpClient) _httpClient.Dispose();
    }

    public async Task<IReadOnlyList<SponsorBlockSegment>> GetSegmentsAsync(string videoId,
        IReadOnlyCollection<string> categories, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(categories);
        cancellationToken.ThrowIfCancellationRequested();
        if (!PlaybackRequest.LooksLikeYouTubeVideoId(videoId)) return [];

        var selectedCategories = categories
            .Where(SponsorBlockCategories.All.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (selectedCategories.Length == 0) return [];

        var cacheKey = BuildCacheKey(videoId, selectedCategories);
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            Logger.Debug("SponsorBlock cache hit for video");
            return cached;
        }

        return await _inFlight.RunAsync(
            cacheKey,
            () => FetchAndCacheAsync(videoId, selectedCategories, cacheKey, _disposeCts.Token),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SponsorBlockSegment>> FetchAndCacheAsync(
        string videoId,
        string[] selectedCategories,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var hashPrefix = PersistentCacheFile.ComputeSha256Hex(videoId, lowerCase: true)[..4];
        var query = "actionType=skip&" +
                    string.Join('&',
                        selectedCategories.Select(static category => $"category={Uri.EscapeDataString(category)}"));
        var url = $"{SkipSegmentsEndpoint}/{hashPrefix}?{query}";

        try
        {
            Logger.Information("Fetching SponsorBlock segments with categories {Categories}", selectedCategories);
            var (statusCode, payload) = await _httpClient.GetJsonAsync(
                url, SponsorBlockJsonContext.Default.SponsorBlockVideoResponseArray,
                cancellationToken).ConfigureAwait(false);
            switch (statusCode)
            {
                case HttpStatusCode.NotFound:
                {
                    IReadOnlyList<SponsorBlockSegment> empty = [];
                    _cache.Set(cacheKey, empty, NegativeCacheTtl);
                    return empty;
                }
                case < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices:
                    Logger.Warning("SponsorBlock request returned HTTP status {StatusCode}", statusCode);
                    return [];
            }

            if (payload is null) return [];

            var videoEntry = payload.FirstOrDefault(v => string.Equals(v.VideoId, videoId, StringComparison.Ordinal));
            if (videoEntry?.Segments is null)
            {
                IReadOnlyList<SponsorBlockSegment> empty = [];
                _cache.Set(cacheKey, empty, NegativeCacheTtl);
                return empty;
            }

            var segments = videoEntry.Segments
                .Where(segment => segment is
                                  {
                                      Id.Length: > 0,
                                      Category: not null,
                                      ActionType: "skip",
                                      Segment: [var start, var end]
                                  } && selectedCategories.Contains(segment.Category, StringComparer.Ordinal) &&
                                  IsValidTimeRange(start, end))
                .Select(static segment => new SponsorBlockSegment(segment.Id!,
                    TimeSpan.FromSeconds(segment.Segment![0]),
                    TimeSpan.FromSeconds(segment.Segment[1]), segment.Category!))
                .OrderBy(static segment => segment.Start)
                .ToArray();

            _cache.Set(cacheKey, segments);
            Logger.Debug("Fetched {Count} SponsorBlock segments", segments.Length);
            return segments;
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            Logger.Warning(exception, "Failed to fetch SponsorBlock segments for video");
            return [];
        }
    }

    private static string BuildCacheKey(string videoId, string[] selectedCategories)
    {
        if (selectedCategories.Length == 1)
            return $"{videoId}\n{selectedCategories[0]}";

        var sorted = (string[])selectedCategories.Clone();
        Array.Sort(sorted, StringComparer.Ordinal);
        return $"{videoId}\n{string.Join(',', sorted)}";
    }

    private static bool IsValidTimeRange(double start, double end)
    {
        return double.IsFinite(start) && double.IsFinite(end) &&
               start >= 0 && end > start && end <= TimeSpan.MaxValue.TotalSeconds;
    }
}

internal sealed record SponsorBlockVideoResponse(
    [property: JsonPropertyName("videoID")]
    string? VideoId,
    [property: JsonPropertyName("segments")]
    SponsorBlockSkipSegment[]? Segments);

internal sealed record SponsorBlockSkipSegment(
    double[]? Segment,
    [property: JsonPropertyName("UUID")] string? Id,
    string? Category,
    string? ActionType);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(SponsorBlockVideoResponse[]))]
internal partial class SponsorBlockJsonContext : JsonSerializerContext;