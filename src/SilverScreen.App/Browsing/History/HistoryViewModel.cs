using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.History;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.History;

public sealed class HistoryViewModel : IVideoListSource
{
    private static readonly ILogger Logger = Log.ForContext<HistoryViewModel>();
    private readonly PagedFeedEngine _engine;
    private readonly Action? _openWebLogin;
    private readonly ISessionService? _sessionService;
    private bool _disposed;

    public HistoryViewModel(
        IAuthenticatedHistoryService historyService,
        ISessionService? sessionService = null,
        Action? openWebLogin = null)
    {
        ArgumentNullException.ThrowIfNull(historyService);
        _sessionService = sessionService;
        _openWebLogin = openWebLogin;

        _engine = PagedFeedEngine.Create(
            historyService.LoadFirstPageAsync,
            (_, count, ct) => historyService.LoadNextPageAsync(count, ct),
            res =>
            {
                var isSuccess = res.Status is AuthenticatedFeedStatus.Success or AuthenticatedFeedStatus.Empty;
                var hasContinuation = isSuccess && !string.IsNullOrEmpty(res.FeedPage.ContinuationToken);
                return new FeedPageResult(
                    res.FeedPage.Videos,
                    hasContinuation ? res.FeedPage.ContinuationToken : null,
                    isSuccess,
                    SessionGate.IsAuthInvalid(res.Status) ? SessionGate.SessionNoLongerValidMessage : res.StatusMessage,
                    AuthenticationStatus: res.Status switch
                    {
                        AuthenticatedFeedStatus.AuthenticationRequired => FeedAuthenticationStatus.Required,
                        AuthenticatedFeedStatus.AuthenticationRejected => FeedAuthenticationStatus.Rejected,
                        _ => FeedAuthenticationStatus.None
                    });
            },
            (_, _, state) => MapStatus(state),
            defaultTitle: "History");

        if (sessionService is not null)
            sessionService.SessionChanged += OnSessionChanged;

        if (!IsSessionActive())
            _engine.Reset();
    }

    public bool HasMore => _engine.HasMore;
    public VideoListPresentationState State => _engine.State;

    public event EventHandler<VideoListPresentationState>? StateChanged
    {
        add => _engine.StateChanged += value;
        remove => _engine.StateChanged -= value;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_sessionService is not null)
            _sessionService.SessionChanged -= OnSessionChanged;
        _engine.Dispose();
    }

    public Task RefreshAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsSessionActive())
        {
            _engine.Reset();
            return Task.CompletedTask;
        }

        Logger.Debug("Refreshing watch history");
        return _engine.RefreshAsync(count);
    }

    public Task LoadMoreAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return !IsSessionActive() ? Task.CompletedTask : _engine.LoadMoreAsync(count);
    }

    public Task LoadAsync(int count = VideoFeedConstants.DefaultPageSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return State.Videos.Count == 0 && !State.IsLoading ? RefreshAsync(count) : Task.CompletedTask;
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (IsSessionActive())
        {
            if (State.Videos.Count > 0)
                RefreshAsync().FireAndForget(Logger);
        }
        else
        {
            _engine.Reset();
        }
    }

    private bool IsSessionActive()
    {
        return SessionGate.RequireSignedIn(_sessionService);
    }

    private VideoListStatus MapStatus(FeedEngineState state)
    {
        if (state.LastError is not null)
            return new VideoListStatus(
                SessionGate.HistoryErrorTitle, SessionGate.HistoryErrorMessage, "network-error-symbolic", true);

        var isRequired = state.AuthenticationStatus == FeedAuthenticationStatus.Required;
        var isRejected = state.AuthenticationStatus == FeedAuthenticationStatus.Rejected || !IsSessionActive();
        if (isRequired || isRejected)
            return new VideoListStatus(
                SessionGate.HistorySignedOutTitle,
                isRejected ? SessionGate.SessionNoLongerValidMessage : SessionGate.HistorySignedOutMessage,
                "avatar-default-symbolic",
                false,
                _openWebLogin is null
                    ? null
                    : isRejected
                        ? SessionGate.SignInAgainActionLabel
                        : SessionGate.SignInActionLabel,
                _openWebLogin);

        if (!state.IsSuccess)
            return new VideoListStatus(
                SessionGate.HistoryErrorTitle, SessionGate.HistoryErrorMessage, "network-error-symbolic", true);

        return new VideoListStatus(
            SessionGate.HistoryEmptyTitle, SessionGate.HistoryEmptyMessage, "document-open-recent-symbolic");
    }
}