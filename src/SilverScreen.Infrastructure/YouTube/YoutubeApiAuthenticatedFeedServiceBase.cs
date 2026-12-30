using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using YoutubeAPI.Exceptions;
using VideoSummary = SilverScreen.Core.Domain.VideoSummary;

namespace SilverScreen.Infrastructure.YouTube;

public sealed record AuthenticatedFeedMessages(
    string FeedLabel,
    string AuthRequired,
    string Empty,
    string NoContinuation,
    string InvalidContinuation,
    string Success,
    string LoadError);

/// <summary>
///     Shared session-gated pagination, generation tracking, deduplication, and error handling
///     for authenticated YoutubeAPI feeds (Home, History, Subscriptions).
/// </summary>
public abstract class YoutubeApiAuthenticatedFeedServiceBase<TContinuation>(
    ISessionService sessionService,
    IYouTubeClientProvider clientProvider,
    AuthenticatedFeedMessages messages,
    ILogger logger) : IDisposable
    where TContinuation : class
{
    private readonly HashSet<string> _loadedVideoIds = new(StringComparer.Ordinal);
    private readonly List<VideoSummary> _loadedVideos = [];
    private readonly Lock _lock = new();
    private string? _continuationToken;
    private long _requestGeneration;

    private bool _subscribed;

    private ISessionService SessionService { get; } =
        InitSession(sessionService ?? throw new ArgumentNullException(nameof(sessionService)));

    protected IYouTubeClientProvider ClientProvider { get; } =
        clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));

    protected ILogger Logger => logger;

    public void Dispose()
    {
        if (_subscribed)
            SessionService.SessionChanged -= OnSessionChanged;
        GC.SuppressFinalize(this);
    }

    private static ISessionService InitSession(ISessionService session)
    {
        return session;
    }

    private void EnsureSubscribed()
    {
        if (_subscribed) return;
        lock (_lock)
        {
            if (_subscribed) return;
            _subscribed = true;
            SessionService.SessionChanged += OnSessionChanged;
        }
    }

    public Task<AuthenticatedFeedResult> LoadFirstPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        return LoadFirstPageCoreAsync(count, cancellationToken);
    }

    public Task<AuthenticatedFeedResult> LoadNextPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        return LoadNextPageCoreAsync(count, cancellationToken);
    }

    protected abstract TContinuation ImportContinuation(string token);

    protected abstract Task<(IReadOnlyList<VideoSummary> Videos, string? NextToken)> FetchRawPageAsync(
        TContinuation? continuation, int pageSize, bool isFirstPage,
        HashSet<string> knownVideoIds, CancellationToken cancellationToken);

    protected Task<AuthenticatedFeedResult> LoadFirstPageCoreAsync(int count, CancellationToken ct)
    {
        EnsureSubscribed();
        var pageSize = Math.Max(count, 1);
        if (!IsSessionActive())
        {
            InvalidateAndClearCachedResults();
            return Task.FromResult(new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.AuthenticationRequired, FeedPage.Empty, messages.AuthRequired));
        }

        return FetchPageCoreAsync(null, pageSize, true, BeginRequest(), ct);
    }

    protected Task<AuthenticatedFeedResult> LoadNextPageCoreAsync(int count, CancellationToken ct)
    {
        EnsureSubscribed();
        var pageSize = Math.Max(count, 1);
        if (!IsSessionActive())
        {
            InvalidateAndClearCachedResults();
            return Task.FromResult(new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.AuthenticationRequired, FeedPage.Empty, messages.AuthRequired));
        }

        var generation = BeginRequest();
        string? token;
        lock (_lock)
        {
            token = _continuationToken;
        }

        if (string.IsNullOrWhiteSpace(token))
            return Task.FromResult(new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.Empty, GetCachedFeedPage(), messages.NoContinuation));

        TContinuation continuation;
        try
        {
            continuation = ImportContinuation(token);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Logger.Warning(ex, "Could not import {FeedLabel} continuation", messages.FeedLabel);
            return Task.FromResult(new AuthenticatedFeedResult(
                AuthenticatedFeedStatus.Empty, GetCachedFeedPage(), messages.InvalidContinuation));
        }

        return FetchPageCoreAsync(continuation, pageSize, false, generation, ct);
    }

    private async Task<AuthenticatedFeedResult> FetchPageCoreAsync(
        TContinuation? continuation, int pageSize, bool isFirstPage, long generation, CancellationToken ct)
    {
        try
        {
            HashSet<string> knownVideoIds;
            lock (_lock)
            {
                knownVideoIds = isFirstPage
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : new HashSet<string>(_loadedVideoIds, StringComparer.Ordinal);
            }

            var (videos, nextToken) = await FetchRawPageAsync(continuation, pageSize, isFirstPage, knownVideoIds, ct)
                .ConfigureAwait(false);

            if (videos.Count == 0 && isFirstPage)
            {
                lock (_lock)
                {
                    if (generation == _requestGeneration && IsSessionActive())
                    {
                        _loadedVideos.Clear();
                        _loadedVideoIds.Clear();
                        _continuationToken = nextToken;
                    }
                }

                return new AuthenticatedFeedResult(
                    AuthenticatedFeedStatus.Empty,
                    string.IsNullOrWhiteSpace(nextToken) ? FeedPage.Empty : new FeedPage(videos, nextToken),
                    messages.Empty);
            }

            lock (_lock)
            {
                if (generation == _requestGeneration && IsSessionActive())
                {
                    if (isFirstPage)
                    {
                        _loadedVideos.Clear();
                        _loadedVideoIds.Clear();
                    }

                    foreach (var video in videos)
                        if (_loadedVideoIds.Add(video.Id))
                            _loadedVideos.Add(video);

                    _continuationToken = nextToken;
                }
            }

            return new AuthenticatedFeedResult(AuthenticatedFeedStatus.Success, new FeedPage(videos, nextToken),
                messages.Success);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (YouTubeException ex) when (YoutubeApiFeedHelpers.IsAuthenticationFailure(ex))
        {
            Logger.Warning(ex, "YoutubeAPI rejected authentication while loading {FeedLabel}", messages.FeedLabel);
            TryClearCachedResults(generation);
            return new AuthenticatedFeedResult(AuthenticatedFeedStatus.AuthenticationRejected, FeedPage.Empty,
                SessionGate.ServiceAuthenticationRejectedMessage);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed while loading {FeedLabel}", messages.FeedLabel);
            return new AuthenticatedFeedResult(AuthenticatedFeedStatus.TemporaryBackendFailure, GetCachedFeedPage(),
                messages.LoadError);
        }
    }

    private FeedPage GetCachedFeedPage()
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
            _loadedVideoIds.Clear();
            _continuationToken = null;
        }
    }

    protected void TryClearCachedResults(long generation)
    {
        lock (_lock)
        {
            if (generation != _requestGeneration) return;
            _loadedVideos.Clear();
            _loadedVideoIds.Clear();
            _continuationToken = null;
        }
    }

    private long BeginRequest()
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