namespace SilverScreen.Core.Browsing.Home;

public interface IAuthenticatedHomeFeedService
{
    Task<AuthenticatedFeedResult> LoadFirstPageAsync(int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default);

    Task<AuthenticatedFeedResult> LoadNextPageAsync(int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default);
}
