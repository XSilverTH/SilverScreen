using System.Runtime.CompilerServices;
using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player.Live;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.Live;
using YoutubeAPI.Models.ValueTypes;

namespace SilverScreen.Infrastructure.Player.Live;

public sealed class YoutubeApiLiveStreamService(IYouTubeClientProvider clientProvider) : ILiveStreamService
{
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiLiveStreamService>();

    public async Task<LiveStatusInfo?> GetStatusAsync(string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return null;

        try
        {
            var client = clientProvider.GetClient();
            var snapshot = await client.Live.GetStatusAsync(VideoId.Parse(videoId), cancellationToken)
                .ConfigureAwait(false);
            return MapStatus(snapshot);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to get live status for {VideoId}", videoId);
            return null;
        }
    }

    public async Task<LiveStatusInfo?> WaitUntilLiveAsync(
        string videoId,
        IProgress<LiveStatusInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return null;

        var client = clientProvider.GetClient();
        var options = new WaitUntilLiveOptions
        {
            Progress = progress is null
                ? null
                : new Progress<LiveStatusSnapshot>(s => progress.Report(MapStatus(s)))
        };

        var snapshot = await client.Live.WaitUntilLiveAsync(VideoId.Parse(videoId), options, cancellationToken)
            .ConfigureAwait(false);
        return MapStatus(snapshot);
    }

    public async IAsyncEnumerable<LiveMetadataSnapshot> WatchMetadataUpdatesAsync(
        string videoId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            yield break;

        var client = clientProvider.GetClient();
        await foreach (var update in client.Live
                           .WatchMetadataUpdatesAsync(VideoId.Parse(videoId), cancellationToken)
                           .ConfigureAwait(false))
            yield return new LiveMetadataSnapshot(
                update.VideoId.Value,
                update.ConcurrentViewers,
                update.ViewCountText,
                update.LikeCount,
                update.Title,
                update.Description,
                update.IsLive,
                update.ObservedAt);
    }

    internal static VideoBroadcastState MapBroadcastState(LiveBroadcastState state)
    {
        return state switch
        {
            LiveBroadcastState.Upcoming => VideoBroadcastState.Upcoming,
            LiveBroadcastState.Live => VideoBroadcastState.Live,
            LiveBroadcastState.Ended => VideoBroadcastState.Replay,
            _ => VideoBroadcastState.None
        };
    }

    private static LiveStatusInfo MapStatus(LiveStatusSnapshot snapshot)
    {
        return new LiveStatusInfo(
            snapshot.VideoId.Value,
            MapBroadcastState(snapshot.State),
            snapshot.IsPremiere,
            snapshot.ScheduledStartTime,
            snapshot.StartedAt,
            snapshot.EndedAt,
            snapshot.ConcurrentViewers,
            snapshot.SuggestedPollInterval,
            snapshot.OfflineMessage,
            snapshot.IsPlayable);
    }
}