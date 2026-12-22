using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Infrastructure.Player;

/// <summary>
/// Fetches dislike estimates from returnyoutubedislike.com. Unless
/// <see cref="AppPreferences.RydEnabled" />
/// is explicitly true, every call fails closed to null —
/// no HTTP traffic and no cached (possibly stale) entries are served. The per-video
/// cache is bounded to
/// <see cref="MaxCachedVideos" />
/// LRU entries with singleflight deduplication.
/// </summary>
public sealed class ReturnYouTubeDislikeService : IVideoEngagementService, IDisposable
{
    /// <summary>Maximum cached videos; the least-recently-used entry is evicted past this bound.</summary>
    internal const int MaxCachedVideos = 100;

    private static readonly ILogger Logger = Log.ForContext<ReturnYouTubeDislikeService>();
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    private static readonly Uri VotesEndpoint = new("https://returnyoutubedislikeapi.com/votes");
    private readonly BoundedLruCache<string, VideoEngagement> _cache = new(MaxCachedVideos, StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _disposeHttpClient;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, Lazy<Task<VideoEngagement?>>> _inFlight = new(StringComparer.Ordinal);
    private readonly IPreferencesService? _preferencesService;

    public ReturnYouTubeDislikeService()
        : this(DefaultHttpClientFactory.Create(DefaultTimeout), true)
    {
    }

    public ReturnYouTubeDislikeService(IPreferencesService preferencesService)
        : this(DefaultHttpClientFactory.Create(DefaultTimeout), preferencesService, true)
    {
    }

    public ReturnYouTubeDislikeService(HttpClient httpClient, bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _disposeHttpClient = disposeHttpClient;
    }

    public ReturnYouTubeDislikeService(HttpClient httpClient, IPreferencesService preferencesService,
        bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(preferencesService);
        _httpClient = httpClient;
        _preferencesService = preferencesService;
        _disposeHttpClient = disposeHttpClient;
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
            // Fail closed: no network and no cached (possibly stale) entries while disabled.
            _cache.Clear();
            return null;
        }

        if (_cache.TryGetValue(videoId, out var cached))
        {
            Logger.Debug("ReturnYouTubeDislike cache hit for video");
            return cached;
        }

        var lazy = _inFlight.GetOrAdd(videoId, key =>
        {
            var entry = new System.Runtime.CompilerServices.StrongBox<Lazy<Task<VideoEngagement?>>>();
            var created = new Lazy<Task<VideoEngagement?>>(
                () => ExecuteSingleflightAsync(key, entry.Value!),
                LazyThreadSafetyMode.ExecutionAndPublication);
            entry.Value = created;
            return created;
        });

        var result = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (IsEnabled())
            return result;

        _cache.Clear();
        return null;
    }

    private async Task<VideoEngagement?> ExecuteSingleflightAsync(
        string videoId,
        Lazy<Task<VideoEngagement?>> self)
    {
        try
        {
            return await FetchAndCacheAsync(videoId, _disposeCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<VideoEngagement?>>>(videoId, self));
        }
    }

    private async Task<VideoEngagement?> FetchAndCacheAsync(string videoId, CancellationToken cancellationToken)
    {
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

        var requestUri = new UriBuilder(VotesEndpoint)
        {
            Query = $"videoId={Uri.EscapeDataString(videoId)}"
        }.Uri;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Version = _httpClient.DefaultRequestVersion;
            request.VersionPolicy = _httpClient.DefaultVersionPolicy;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
            {
                Logger.Warning("ReturnYouTubeDislike returned HTTP status {StatusCode}", response.StatusCode);
                return null;
            }

            await using var responseStream =
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var payload = await JsonSerializer.DeserializeAsync(responseStream,
                    ReturnYouTubeDislikeJsonContext.Default.ReturnYouTubeDislikeResponse, cancellationToken)
                .ConfigureAwait(false);
            if (payload is null || !string.Equals(payload.Id, videoId, StringComparison.Ordinal)
                                || payload.Dislikes < 0)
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
        // No preferences handle (legacy/test construction) fails closed as well.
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