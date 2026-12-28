using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using YoutubeAPI.Exceptions;
using VideoSummary = SilverScreen.Core.Domain.VideoSummary;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>
///     Shared session-gated pagination, generation tracking, deduplication, and error handling
///     for authenticated YoutubeAPI feeds (Home, History, Subscriptions).
/// </summary>
public abstract class YoutubeApiAuthenticatedFeedServiceBase<TContinuation> : IDisposable
    where TContinuation : class
{
    private readonly List<VideoSummary> _loadedVideos = [];
    private readonly Lock _lock = new();
    private string? _continuationToken;
    private long _requestGeneration;

    protected YoutubeApiAuthenticatedFeedServiceBase(
        ISessionService sessionService,
        IYouTubeClientProvider clientProvider)
    {
        SessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        ClientProvider = clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));
        SessionService.SessionChanged += OnSessionChanged;
    }

    protected ISessionService SessionService { get; }
    protected IYouTubeClientProvider ClientProvider { get; }

    protected abstract ILogger Logger { get; }
    protected abstract string FeedLabel { get; }
    protected abstract string AuthRequiredMessage { get; }
    protected abstract string EmptyFeedMessage { get; }
    protected abstract string NoContinuationMessage { get; }
    protected abstract string InvalidContinuationMessage { get; }
    protected abstract string SuccessMessage { get; }
    protected abstract string LoadErrorMessage { get; }

    public void Dispose()
    {
        SessionService.SessionChanged -= OnSessionChanged;
    }

    protected abstract TContinuation ImportContinuation(string token);

    protected abstract Task<(IReadOnlyList<VideoSummary> Videos, string? NextToken)> FetchRawPageAsync(
        TContinuation? continuation,
        int pageSize,
        bool isFirstPage,
        HashSet<string> knownVideoIds,
        CancellationToken cancellationToken);

    protected async Task<AuthenticatedFeedResult> LoadFirstPageCoreAsync(
        int count,
        CancellationToken cancellationToken)
    {
        var pageSize = Math.Max(count, 1);
        if (!IsSessionActive())
        {
            InvalidateAndClearCachedResults();
            return new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.AuthenticationRequired,
                FeedPage.Empty,
                AuthRequiredMessage);
        }

        var generation = BeginRequest();
        return await FetchPageCoreAsync(null, pageSize, true, generation, cancellationToken).ConfigureAwait(false);
    }

    protected async Task<AuthenticatedFeedResult> LoadNextPageCoreAsync(
        int count,
        CancellationToken cancellationToken)
    {
        var pageSize = Math.Max(count, 1);
        if (!IsSessionActive())
        {
            InvalidateAndClearCachedResults();
            return new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.AuthenticationRequired,
                FeedPage.Empty,
                AuthRequiredMessage);
        }

        var generation = BeginRequest();
        string? token;
        lock (_lock)
        {
            token = _continuationToken;
        }

        if (string.IsNullOrWhiteSpace(token))
            return new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.Empty,
                GetCachedFeedPage(),
                NoContinuationMessage);

        TContinuation continuation;
        try
        {
            continuation = ImportContinuation(token);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Logger.Warning(exception, "Could not import {FeedLabel} continuation", FeedLabel);
            return new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.Empty,
                GetCachedFeedPage(),
                InvalidContinuationMessage);
        }

        return await FetchPageCoreAsync(continuation, pageSize, false, generation, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<AuthenticatedFeedResult> FetchPageCoreAsync(
        TContinuation? continuation,
        int pageSize,
        bool isFirstPage,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var knownVideoIds = new HashSet<string>(StringComparer.Ordinal);
            if (!isFirstPage)
                lock (_lock)
                {
                    foreach (var video in _loadedVideos)
                        knownVideoIds.Add(video.Id);
                }

            var (videos, nextToken) = await FetchRawPageAsync(
                    continuation, pageSize, isFirstPage, knownVideoIds, cancellationToken)
                .ConfigureAwait(false);

            if (videos.Count == 0 && isFirstPage)
            {
                lock (_lock)
                {
                    if (generation == _requestGeneration && IsSessionActive())
                    {
                        _loadedVideos.Clear();
                        _continuationToken = nextToken;
                    }
                }

                return new AuthenticatedFeedResult(
                    AuthenticatedFeedStatus.Empty,
                    string.IsNullOrWhiteSpace(nextToken) ? FeedPage.Empty : new FeedPage(videos, nextToken),
                    EmptyFeedMessage);
            }

            lock (_lock)
            {
                if (generation == _requestGeneration && IsSessionActive())
                {
                    if (isFirstPage)
                        _loadedVideos.Clear();

                    foreach (var video in videos)
                        if (_loadedVideos.All(existing => existing.Id != video.Id))
                            _loadedVideos.Add(video);

                    _continuationToken = nextToken;
                }
            }

            return new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.Success,
                new FeedPage(videos, nextToken),
                SuccessMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (YouTubeException exception) when (YoutubeApiFeedHelpers.IsAuthenticationFailure(exception))
        {
            Logger.Warning(exception, "YoutubeAPI rejected authentication while loading {FeedLabel}", FeedLabel);
            TryClearCachedResults(generation);
            return new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.AuthenticationRejected,
                FeedPage.Empty,
                SessionGate.ServiceAuthenticationRejectedMessage);
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed while loading {FeedLabel}", FeedLabel);
            return new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.TemporaryBackendFailure,
                GetCachedFeedPage(),
                LoadErrorMessage);
        }
    }

    protected FeedPage GetCachedFeedPage()
    {
        lock (_lock)
        {
            return _loadedVideos.Count == 0 && _continuationToken is null
                ? FeedPage.Empty
                : new FeedPage([.. _loadedVideos], _continuationToken);
        }
    }

    protected bool IsSessionActive()
    {
        return SessionGate.RequireSignedIn(SessionService);
    }

    protected void InvalidateAndClearCachedResults()
    {
        lock (_lock)
        {
            ++_requestGeneration;
            _loadedVideos.Clear();
            _continuationToken = null;
        }
    }

    protected void TryClearCachedResults(long generation)
    {
        lock (_lock)
        {
            if (generation != _requestGeneration)
                return;

            _loadedVideos.Clear();
            _continuationToken = null;
        }
    }

    protected long BeginRequest()
    {
        lock (_lock)
        {
            return ++_requestGeneration;
        }
    }

    protected long GetCurrentGeneration()
    {
        lock (_lock)
        {
            return _requestGeneration;
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        InvalidateAndClearCachedResults();
    }
}