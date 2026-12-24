using Serilog;
using SilverScreen.Core.Browsing.Search;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.Search;
using CoreSearchRequest = SilverScreen.Core.Browsing.Search.SearchRequest;
using SearchRequest = YoutubeAPI.Models.Search.SearchRequest;

namespace SilverScreen.Infrastructure.Browsing.Search;

/// <summary>Searches YouTube through the configured YoutubeAPI client with brief first-page caching.</summary>
public sealed class YoutubeApiSearchService(
    IYouTubeClientProvider clientProvider,
    TimeProvider? timeProvider = null) : ISearchService
{
    private const int MaxCachedQueries = 16;
    private static readonly TimeSpan FirstPageCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiSearchService>();

    private readonly IYouTubeClientProvider _clientProvider =
        clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));

    private readonly BoundedLruCache<string, CachedSearchPage> _firstPageCache =
        new(MaxCachedQueries, StringComparer.OrdinalIgnoreCase, timeProvider);

    public async Task<SearchResultPage> SearchAsync(CoreSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Query))
            return SearchResultPage.Empty;

        try
        {
            var client = _clientProvider.GetClient();
            var normalizedQuery = request.Query.Trim();
            if (request.ContinuationToken is null &&
                _firstPageCache.TryGetValue(normalizedQuery, out var cached) &&
                ReferenceEquals(cached.Client, client))
                return cached.Page;

            var page = request.ContinuationToken is null
                ? await client.Search.GetPageAsync(
                    new SearchRequest(normalizedQuery, SearchKind.Video),
                    cancellationToken).ConfigureAwait(false)
                : await client.Search.GetPageAsync(
                        SearchContinuation.Import(request.ContinuationToken), cancellationToken)
                    .ConfigureAwait(false);

            var videos = page.Items
                .OfType<VideoSearchResult>()
                .Where(static result => !result.Video.IsShort)
                .Select(static result => YoutubeApiFeedHelpers.MapVideo(result.Video))
                .ToArray();
            var continuationToken = page.Next?.Export();

            var resultPage = videos.Length == 0
                ? new SearchResultPage(videos, "No video results found.", ContinuationToken: continuationToken)
                : new SearchResultPage(
                    videos,
                    $"Found {videos.Length} video result{(videos.Length == 1 ? string.Empty : "s")}.",
                    ContinuationToken: continuationToken);

            if (request.ContinuationToken is null)
                _firstPageCache.Set(normalizedQuery, new CachedSearchPage(client, resultPage), FirstPageCacheTtl);

            return resultPage;
        }
        catch (Exception exception) when (exception is YouTubeException or FormatException)
        {
            Logger.Warning(exception, "YouTube search request failed");
            return SearchResultPage.Failed("Search could not be completed.");
        }
    }

    private sealed record CachedSearchPage(YouTubeClient Client, SearchResultPage Page);
}
