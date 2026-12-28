using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Browsing.Search;

public sealed record SearchRequest(
    string Query,
    int Count = VideoFeedConstants.DefaultPageSize,
    string? ContinuationToken = null);

public sealed record SearchResultPage(
    IReadOnlyList<VideoSummary> Videos,
    string? StatusMessage = null,
    bool IsSuccess = true,
    string? ContinuationToken = null)
{
    public static SearchResultPage Empty { get; } = new([], "No results found.");

    public static SearchResultPage Failed(string message)
    {
        return new SearchResultPage([], message, false);
    }
}

public interface ISearchService
{
    Task<SearchResultPage> SearchAsync(SearchRequest request, CancellationToken cancellationToken);
}

public interface ISearchSuggestionService
{
    Task<IReadOnlyList<string>> GetSuggestionsAsync(string query, CancellationToken cancellationToken = default);
}