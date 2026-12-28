namespace SilverScreen.Core.Browsing;

public enum AuthenticatedFeedStatus
{
    Success,
    AuthenticationRequired,
    AuthenticationRejected,
    TemporaryBackendFailure,
    Empty
}

public sealed record AuthenticatedFeedResult(
    AuthenticatedFeedStatus Status,
    FeedPage FeedPage,
    string StatusMessage)
{
    public override string ToString()
    {
        return
            $"Status: {Status}, VideoCount: {FeedPage.Videos.Count}, HasContinuation: {!string.IsNullOrEmpty(FeedPage.ContinuationToken)}, StatusMessage: {StatusMessage}";
    }
}