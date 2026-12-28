using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Player;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.ValueTypes;

namespace SilverScreen.Infrastructure.Player;

/// <summary>Reads and changes YouTube video ratings through the typed YoutubeAPI client.</summary>
public sealed class YoutubeApiRatingService(
    IYouTubeClientProvider clientProvider,
    ISessionService sessionService) : IYouTubeRatingService
{
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiRatingService>();

    private readonly IYouTubeClientProvider _clientProvider =
        clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));

    private readonly ISessionService _sessionService =
        sessionService ?? throw new ArgumentNullException(nameof(sessionService));

    public async Task<YouTubeRatingState> GetRatingStateAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        if (!VideoId.TryParse(videoId, out var parsedVideoId) || !HasAuthenticatedSession())
            return YouTubeRatingState.None;

        try
        {
            var rating = await _clientProvider.GetAuthenticatedClient().Videos
                .GetRatingAsync(parsedVideoId, cancellationToken)
                .ConfigureAwait(false);
            if (!HasAuthenticatedSession())
                return YouTubeRatingState.None;

            return rating switch
            {
                VideoRating.Like => YouTubeRatingState.Like,
                VideoRating.Dislike => YouTubeRatingState.Dislike,
                _ => YouTubeRatingState.None
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.Debug(exception, "Failed to read rating for video");
            return YouTubeRatingState.None;
        }
    }

    public Task<bool> SubmitVoteAsync(
        string videoId, VideoVote vote, CancellationToken cancellationToken = default)
    {
        return vote switch
        {
            VideoVote.Like => SetRatingAsync(videoId, VideoRating.Like, cancellationToken),
            VideoVote.Dislike => SetRatingAsync(videoId, VideoRating.Dislike, cancellationToken),
            _ => Task.FromResult(false)
        };
    }

    public Task<bool> RemoveVoteAsync(
        string videoId, VideoVote vote, CancellationToken cancellationToken = default)
    {
        return vote is VideoVote.Like or VideoVote.Dislike
            ? SetRatingAsync(videoId, VideoRating.None, cancellationToken)
            : Task.FromResult(false);
    }

    private async Task<bool> SetRatingAsync(
        string videoId, VideoRating rating, CancellationToken cancellationToken)
    {
        if (!VideoId.TryParse(videoId, out var parsedVideoId) || !HasAuthenticatedSession())
            return false;

        try
        {
            await _clientProvider.GetAuthenticatedClient().Videos
                .RateAsync(parsedVideoId, rating, cancellationToken)
                .ConfigureAwait(false);
            return HasAuthenticatedSession();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to set rating {Rating} for video", rating);
            return false;
        }
    }

    private bool HasAuthenticatedSession()
    {
        return PersistentCacheFile.TryGetActiveSessionHash(_sessionService) is not null;
    }
}