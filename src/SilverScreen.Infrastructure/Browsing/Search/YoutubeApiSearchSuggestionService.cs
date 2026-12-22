using System.Collections.Concurrent;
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

    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<string>>>> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> GetSuggestionsAsync(
        string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var normalized = query.Trim();
        if (_cache.TryGetValue(normalized, out var cached))
            return cached;

        Lazy<Task<IReadOnlyList<string>>>? created = null;
        var lazy = _inFlight.GetOrAdd(normalized, _ =>
        {
            created = new Lazy<Task<IReadOnlyList<string>>>(
                () => FetchAndCacheAsync(normalized, created!),
                LazyThreadSafetyMode.ExecutionAndPublication);
            return created;
        });

        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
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

    private async Task<IReadOnlyList<string>> FetchAndCacheAsync(
        string normalizedQuery,
        Lazy<Task<IReadOnlyList<string>>> self)
    {
        try
        {
            var results = await _clientProvider.GetClient().Search
                .GetSuggestionsAsync(normalizedQuery, CancellationToken.None)
                .ConfigureAwait(false);
            _cache.Set(normalizedQuery, results, CacheTtl);
            return results;
        }
        catch (Exception exception)
        {
            Logger.Debug(exception, "YoutubeAPI suggestions failed");
            return [];
        }
        finally
        {
            _inFlight.TryRemove(
                new KeyValuePair<string, Lazy<Task<IReadOnlyList<string>>>>(normalizedQuery, self));
        }
    }
}