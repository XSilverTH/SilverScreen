namespace SilverScreen.Core.Browsing.History;

/// <summary>Loads the signed-in account's watch history from YouTube.</summary>
public interface IAuthenticatedHistoryService
{
    Task<AuthenticatedFeedResult> LoadFirstPageAsync(int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default);

    Task<AuthenticatedFeedResult> LoadNextPageAsync(int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default);
}
