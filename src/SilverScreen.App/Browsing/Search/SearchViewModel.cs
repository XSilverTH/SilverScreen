using System.Diagnostics;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Search;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;

namespace SilverScreen.Browsing.Search;

public sealed record SearchNavigationState(string? Query, FeedEngineSnapshot Feed);

public sealed class SearchViewModel : IVideoListSource
{
    /// <summary>
    ///     Single generic status line for every pasted URL that is not a playable video or Shorts
    ///     (channel, playlist, unknown or invalid). Shell shows the returned notice as a toast;
    ///     the search page also surfaces it in its empty status.
    /// </summary>
    private const string UnsupportedUrlMessage =
        "That link isn't playable yet — paste a video or Shorts URL.";

    /// <summary>
    ///     User-visible guidance returned when an empty or whitespace search query is submitted.
    /// </summary>
    public const string EmptyQueryMessage =
        "Enter search terms to find videos.";

    private static readonly ILogger Logger = Log.ForContext<SearchViewModel>();
    private readonly PagedFeedEngine _engine;
    private readonly Lock _lock = new();
    private readonly IPlaybackService _playbackService;
    private readonly ISearchService _searchService;
    private readonly ISearchSuggestionService? _suggestionService;
    private bool _disposed;

    public SearchViewModel(
        ISearchService searchService,
        IPlaybackService playbackService,
        ISearchSuggestionService? suggestionService = null)
    {
        _searchService = searchService ?? throw new ArgumentNullException(nameof(searchService));
        _playbackService = playbackService ?? throw new ArgumentNullException(nameof(playbackService));
        _suggestionService = suggestionService;

        _engine = new PagedFeedEngine(
            FetchSearchPageAsync,
            (_, _, state) => MapStatus(state),
            null,
            "Loading more results…",
            new VideoListStatus("No results found", "Search results will appear here.", "system-search-symbolic"),
            "Search",
            clearOnRefresh: true);
    }

    public string Summary => State.Status.Description ?? string.Empty;

    public Func<string, Task>? OpenChannelRequested { get; set; }

    public Func<string, Task>? OpenPostRequested { get; set; }

    public string? CurrentQuery
    {
        get
        {
            lock (_lock)
            {
                return field;
            }
        }
        private set
        {
            lock (_lock)
            {
                field = value;
            }
        }
    }

    public bool HasMore => _engine.HasMore;


    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.Dispose();
    }

    public VideoListPresentationState State => _engine.State;

    public event EventHandler<VideoListPresentationState>? StateChanged
    {
        add => _engine.StateChanged += value;
        remove => _engine.StateChanged -= value;
    }

    public Task RefreshAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        return CurrentQuery is null ? Task.CompletedTask : _engine.RefreshAsync(count);
    }

    public Task LoadMoreAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ThrowIfDisposed();
        return _engine.LoadMoreAsync(count);
    }

    /// <summary>
    ///     Checks if the provided text represents a direct YouTube video or Shorts URL.
    /// </summary>
    public static bool IsDirectVideoUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parsed = YouTubeUrlParser.Parse(text.Trim());
        return parsed is YouTubeUrlParseResult.Video or YouTubeUrlParseResult.Shorts;
    }

    /// <summary>
    ///     Checks if the provided text represents a YouTube channel URL or handle.
    /// </summary>
    public static bool IsChannelTarget(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (trimmed.StartsWith('@') && !trimmed.Contains(' '))
            return true;

        return YouTubeUrlParser.Parse(trimmed) is YouTubeUrlParseResult.Channel;
    }

    /// <summary>
    ///     Checks if the provided text represents a direct YouTube community post URL.
    /// </summary>
    public static bool IsPostTarget(string? text)
    {
        return !string.IsNullOrWhiteSpace(text) &&
               YouTubeUrlParser.Parse(text.Trim()) is YouTubeUrlParseResult.Post;
    }


    public void Reset()
    {
        ThrowIfDisposed();
        CurrentQuery = null;
        _engine.Reset(
            new VideoListStatus("No results found", "Search results will appear here.", "system-search-symbolic"),
            "Search results will appear here.");
    }

    public SearchNavigationState CaptureNavigationState()
    {
        ThrowIfDisposed();
        return new SearchNavigationState(CurrentQuery, _engine.CaptureSnapshot());
    }

    public void RestoreNavigationState(SearchNavigationState navigationState)
    {
        ArgumentNullException.ThrowIfNull(navigationState);
        ThrowIfDisposed();
        CurrentQuery = navigationState.Query;
        _engine.RestoreSnapshot(navigationState.Feed);
    }


    public async Task<IReadOnlyList<string>> FetchSuggestionsAsync(string text,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var query = text.Trim();
        if (string.IsNullOrWhiteSpace(query) || _suggestionService is null)
            return [];

        try
        {
            return await _suggestionService.GetSuggestionsAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to fetch search suggestions");
            return [];
        }
    }

    /// <summary>
    ///     Handles a submitted search entry. Returns null when the submit was handled cleanly
    ///     (video/Shorts playback started or a text search launched); otherwise returns a
    ///     user-visible guidance string the shell should surface as a transient toast.
    ///     Search-page state always reflects the outcome too, so nothing fails silently.
    /// </summary>
    public async Task<string?> SubmitAsync(string text, int count = VideoFeedConstants.DefaultPageSize)
    {
        Logger.Debug("Search submitted");
        var query = text.Trim();
        if (string.IsNullOrWhiteSpace(query)) return EmptyQueryMessage;

        try
        {
            var parsedUrl = YouTubeUrlParser.Parse(query);
            if (parsedUrl is YouTubeUrlParseResult.Post(var postId) && OpenPostRequested is not null)
            {
                await OpenPostRequested(postId).ConfigureAwait(false);
                return null;
            }

            if (parsedUrl is YouTubeUrlParseResult.Channel(var channelPath) && OpenChannelRequested is not null)
            {
                await OpenChannelRequested(channelPath).ConfigureAwait(false);
                return null;
            }

            if (query.StartsWith('@') && !query.Contains(' ') && OpenChannelRequested is not null)
            {
                await OpenChannelRequested(query).ConfigureAwait(false);
                return null;
            }

            return parsedUrl switch
            {
                YouTubeUrlParseResult.Video or YouTubeUrlParseResult.Shorts =>
                    await PlayYouTubeUrlAsync(parsedUrl).ConfigureAwait(false),
                YouTubeUrlParseResult.Channel or YouTubeUrlParseResult.Playlist or YouTubeUrlParseResult.Post
                    or YouTubeUrlParseResult.UnknownYouTube or YouTubeUrlParseResult.Invalid =>
                    ShowUnsupportedUrlNotice(),
                YouTubeUrlParseResult.NotYouTube =>
                    await SearchPlainTextAsync(query, count).ConfigureAwait(false),
                _ => throw new UnreachableException()
            };
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to submit search or play URL");
            return "Could not complete search. Check your network connection and try again.";
        }
    }

    private async Task<string?> SearchPlainTextAsync(string query, int count = VideoFeedConstants.DefaultPageSize)
    {
        ThrowIfDisposed();
        var identityChanged = !string.Equals(CurrentQuery, query, StringComparison.Ordinal);
        CurrentQuery = query;
        if (identityChanged)
            _engine.Reset(
                new VideoListStatus("No results found", "Search results will appear here.", "system-search-symbolic"));

        _engine.SetLoadingMessage(null);
        await _engine.RefreshAsync(count).ConfigureAwait(false);
        return null;
    }

    private async Task<FeedPageResult> FetchSearchPageAsync(string? token, int count, CancellationToken ct)
    {
        var query = CurrentQuery;
        if (query is null)
            return FeedPageResult.Empty;

        var result = await _searchService.SearchAsync(
                new SearchRequest(query, count, token), ct)
            .ConfigureAwait(false);

        return new FeedPageResult(
            result.Videos,
            result.IsSuccess ? result.ContinuationToken : null,
            result.IsSuccess,
            result.StatusMessage ?? (result.IsSuccess ? "Search complete." : "Search failed."));
    }


    /// <summary>
    ///     Surfaces the generic unsupported-link status on the search page itself (via the engine
    ///     status the page already renders) and in view state, so a pasted non-video URL is never
    ///     a silent no-op. Cancels any in-flight text search first so it cannot overwrite the notice.
    /// </summary>
    private string ShowUnsupportedUrlNotice()
    {
        ThrowIfDisposed();
        CurrentQuery = null;
        _engine.Reset(statusMessage: UnsupportedUrlMessage);
        return UnsupportedUrlMessage;
    }

    private async Task<string?> PlayYouTubeUrlAsync(YouTubeUrlParseResult parsedUrl)
    {
        var videoId = parsedUrl switch
        {
            YouTubeUrlParseResult.Video(var id) => id,
            YouTubeUrlParseResult.Shorts(var id) => id,
            YouTubeUrlParseResult.Channel or YouTubeUrlParseResult.Playlist or YouTubeUrlParseResult.Post
                or YouTubeUrlParseResult.UnknownYouTube
                or YouTubeUrlParseResult.Invalid or YouTubeUrlParseResult.NotYouTube => null
        };

        if (videoId is null || parsedUrl.CanonicalWatchUrl is null)
        {
            ShowUnsupportedUrlNotice();
            return UnsupportedUrlMessage;
        }

        var video = VideoSummary.CreatePlaceholder(
            videoId,
            parsedUrl is YouTubeUrlParseResult.Shorts,
            parsedUrl.CanonicalWatchUrl);
        try
        {
            var result = await _playbackService.PlayAsync(new PlaybackRequest([video])).ConfigureAwait(false);
            if (PlaybackResult.IsSuccessStatus(result)) return null;
            Logger.Warning("Playback failed for pasted URL: {Result}", result);
            return result;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to start playback for pasted URL");
            return "Could not start playback. Check your network connection and try again.";
        }
    }


    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static VideoListStatus MapStatus(FeedEngineState state)
    {
        if (!state.IsSuccess || state.LastError != null)
        {
            var description = state.StatusMessage ?? "Search could not be completed.";
            return new VideoListStatus(
                "Could not complete search",
                description,
                "network-error-symbolic",
                true);
        }

        if (!string.IsNullOrWhiteSpace(state.StatusMessage))
            return new VideoListStatus(
                "Search",
                state.StatusMessage,
                "system-search-symbolic");

        const string emptyDescription = "Try different keywords or check spelling.";

        return new VideoListStatus(
            "No results found",
            emptyDescription,
            "system-search-symbolic");
    }
}