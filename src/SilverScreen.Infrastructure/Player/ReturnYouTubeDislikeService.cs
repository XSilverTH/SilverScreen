using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Infrastructure.Player;

/// <summary>
///     Fetches dislike estimates from returnyoutubedislike.com. Fails closed to null unless
///     <see cref="AppPreferences.RydEnabled" /> is explicitly true.
/// </summary>
public sealed class ReturnYouTubeDislikeService : IVideoEngagementService, IDisposable
{
    internal const int MaxCachedVideos = 100;
    private const string VotesEndpoint = "https://returnyoutubedislikeapi.com/votes";

    private static readonly ILogger Logger = Log.ForContext<ReturnYouTubeDislikeService>();
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    private readonly BoundedLruCache<string, VideoEngagement> _cache = new(MaxCachedVideos, StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _disposeHttpClient;
    private readonly HttpClient _httpClient;
    private readonly SingleflightGroup<string, VideoEngagement?> _inFlight = new(StringComparer.Ordinal);
    private readonly IPreferencesService? _preferencesService;

    public ReturnYouTubeDislikeService(
        IHttpClientFactory httpClientFactory,
        IPreferencesService preferencesService)
        : this(
            (httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory)))
                .CreateClient(HttpClientNames.ReturnYouTubeDislike),
            preferencesService,
            true)
    {
    }

    public ReturnYouTubeDislikeService(
        HttpClient httpClient,
        IPreferencesService? preferencesService = null,
        bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _preferencesService = preferencesService;
        _disposeHttpClient = disposeHttpClient;
    }

    public ReturnYouTubeDislikeService(HttpClient httpClient, bool disposeHttpClient)
        : this(httpClient, null, disposeHttpClient)
    {
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        if (_disposeHttpClient) _httpClient.Dispose();
    }

    public async Task<VideoEngagement?> GetEngagementAsync(string videoId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!PlaybackRequest.LooksLikeYouTubeVideoId(videoId)) return null;
        if (!IsEnabled())
        {
            _cache.Clear();
            return null;
        }

        if (_cache.TryGetValue(videoId, out var cached))
        {
            Logger.Debug("ReturnYouTubeDislike cache hit for video");
            return cached;
        }

        var result = await _inFlight.RunAsync(
            videoId,
            () => FetchAndCacheAsync(videoId, _disposeCts.Token),
            cancellationToken).ConfigureAwait(false);
        if (IsEnabled())
            return result;

        _cache.Clear();
        return null;
    }

    private async Task<VideoEngagement?> FetchAndCacheAsync(string videoId, CancellationToken cancellationToken)
    {
        if (!IsEnabled())
        {
            _cache.Clear();
            return null;
        }

        if (_cache.TryGetValue(videoId, out var cached))
            return cached;

        try
        {
            var url = $"{VotesEndpoint}?videoId={Uri.EscapeDataString(videoId)}";
            var (statusCode, payload) = await _httpClient.GetJsonAsync(
                url, ReturnYouTubeDislikeJsonContext.Default.ReturnYouTubeDislikeResponse,
                cancellationToken).ConfigureAwait(false);
            if (statusCode is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
            {
                Logger.Warning("ReturnYouTubeDislike returned HTTP status {StatusCode}", statusCode);
                return null;
            }

            if (payload is null || !string.Equals(payload.Id, videoId, StringComparison.Ordinal) ||
                payload.Dislikes < 0)
                return null;

            var engagement = new VideoEngagement(null, payload.Dislikes);
            if (IsEnabled())
                _cache.Set(videoId, engagement);
            return engagement;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            Logger.Warning(exception, "Failed to fetch dislike counts for video");
            return null;
        }
    }

    private bool IsEnabled()
    {
        if (_preferencesService is null) return false;
        try
        {
            return _preferencesService.GetPreferences().RydEnabled;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Assuming RYD is disabled: preferences are unreadable");
            return false;
        }
    }
}

internal sealed record ReturnYouTubeDislikeResponse(string Id, long Dislikes);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ReturnYouTubeDislikeResponse))]
internal partial class ReturnYouTubeDislikeJsonContext : JsonSerializerContext;