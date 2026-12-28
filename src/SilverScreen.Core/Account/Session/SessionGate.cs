using SilverScreen.Core.Browsing;

namespace SilverScreen.Core.Account.Session;

/// <summary>
///     Single source of truth for the signed-in session predicate and every
///     session-gate message used by the feed and account surfaces.
/// </summary>
public static class SessionGate
{
    public const string SignInActionLabel = "Sign In";
    public const string SignInAgainActionLabel = "Sign in again";

    public const string HomeSignedOutMessage = "Sign in with Google or use cookies.txt to see your Home feed.";
    public const string HistorySignedOutMessage = "Sign in with Google or use cookies.txt to see your watch history.";
    public const string SubscriptionsSignedOutMessage = "Sign in to YouTube to load your subscriptions.";

    public const string SessionNoLongerValidMessage =
        "Your YouTube sign-in is no longer valid. Sign in again to continue.";

    public const string HomeLoadErrorMessage = "YouTube couldn’t load your Home feed. Try again in a moment.";
    public const string HomeEmptyMessage = "No recommendations are available right now.";

    public const string HomeServiceAuthenticationRequiredMessage = "Sign in to YouTube to load recommendations.";
    public const string HistoryServiceAuthenticationRequiredMessage = "Sign in to YouTube to load your watch history.";
    public const string ServiceAuthenticationRejectedMessage = "The YouTube session was rejected or has expired.";

    public const string HistorySignedOutTitle = "Sign in to see history";
    public const string HistoryErrorTitle = "Could not load history";
    public const string HistoryErrorMessage = "YouTube couldn’t load your watch history. Try again in a moment.";
    public const string HistoryEmptyTitle = "No watch history";
    public const string HistoryEmptyMessage = "Videos you watch on YouTube will appear here.";

    public const string SubscriptionsSignedOutTitle = "Sign in to see subscriptions";
    public const string SubscriptionsErrorTitle = "Could not load subscriptions";
    public const string SubscriptionsErrorMessage = "YouTube couldn’t load your subscriptions. Try again in a moment.";
    public const string SubscriptionsEmptyTitle = "No subscriptions";
    public const string SubscriptionsEmptyMessage = "Channels you subscribe to on YouTube will appear here.";

    public static bool RequireSignedIn(ISessionService? sessionService)
    {
        return TryGetActiveManualCookies(sessionService, out _);
    }

    public static bool TryGetActiveManualCookies(ISessionService? sessionService, out ManualSessionCookies? cookies)
    {
        cookies = null;
        if (sessionService is null)
            return false;

        var session = sessionService.GetCurrentSession();
        var manualCookies = sessionService.GetManualSessionCookies();
        if (session is not { IsSignedIn: true, HasManualSession: true } ||
            manualCookies is null ||
            string.IsNullOrWhiteSpace(manualCookies.Content))
            return false;

        cookies = manualCookies;
        return true;
    }

    public static bool IsAuthInvalid(AuthenticatedFeedStatus status)
    {
        return status is AuthenticatedFeedStatus.AuthenticationRequired
            or AuthenticatedFeedStatus.AuthenticationRejected;
    }
}