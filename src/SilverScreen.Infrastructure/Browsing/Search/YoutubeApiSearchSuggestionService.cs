using Serilog;
using SilverScreen.Core.Browsing.Search;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.YouTube;

namespace SilverScreen.Infrastructure.Browsing.Search;

/// <summary>
///     Loads YouTube query completions through YoutubeAPI with short-lived LRU caching and singleflight
///     deduplication.
/// </summary>
public sealed class YoutubeApiSearchSuggestionService(
    IYouTubeClientProvider clientProvider,
    TimeProvider? timeProvider = null) : ISearchSuggestionService
{
    private const int MaxCachedQueries = 128;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiSearchSuggestionService>();

    private readonly BoundedLruCache<string, IReadOnlyList<string>> _cache =
        new(MaxCachedQueries, StringComparer.OrdinalIgnoreCase, timeProvider);

    private readonly IYouTubeClientProvider _clientProvider =
        clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));

    private readonly SingleflightGroup<string, IReadOnlyList<string>> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> GetSuggestionsAsync(
        string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var normalized = query.Trim();
        if (_cache.TryGetValue(normalized, out var cached))
            return cached;

        try
        {
            return await _inFlight.RunAsync(normalized, async () =>
            {
                try
                {
                    var results = await _clientProvider.GetClient().Search
                        .GetSuggestionsAsync(normalized, CancellationToken.None)
                        .ConfigureAwait(false);
                    _cache.Set(normalized, results, CacheTtl);
                    return results;
                }
                catch (Exception exception)
                {
                    Logger.Debug(exception, "YoutubeAPI suggestions failed");
                    return [];
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.Debug(exception, "YoutubeAPI suggestions failed");
            return [];
        }
    }
}