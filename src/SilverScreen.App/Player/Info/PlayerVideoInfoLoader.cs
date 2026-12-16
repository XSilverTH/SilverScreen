using Giral;
using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;

namespace SilverScreen.Player.Info;

/// <summary>
///     Coordinates asynchronous loading and formatting of video details for the info panel.
/// </summary>
internal sealed class PlayerVideoInfoLoader
{
    private static readonly ILogger Logger = Log.ForContext<PlayerVideoInfoLoader>();
    private readonly AsyncScope _async;
    private readonly IYouTubeMediaResolver _mediaResolver;
    private CancellationTokenSource? _cancellation;
    private int _generation;

    public PlayerVideoInfoLoader(IYouTubeMediaResolver mediaResolver, LifetimeScope lifetime, AsyncScope asyncScope)
    {
        _mediaResolver = mediaResolver ?? throw new ArgumentNullException(nameof(mediaResolver));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        lifetime.OnRetire(Reset);
    }

    public YouTubeVideoDetails? LoadedDetails { get; private set; }
    public string? LoadedError { get; private set; }

    public void Reset()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
        LoadedDetails = null;
        LoadedError = null;
    }

    public async Task<bool> LoadAsync(string videoId, Action onCompleted)
    {
        Reset();
        if (!PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return false;

        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var currentGen = ++_generation;

        YouTubeVideoDetailsResult result;
        try
        {
            result = await _mediaResolver.GetVideoDetailsAsync(videoId, false, cancellation.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load video details");
            result = new YouTubeVideoDetailsResult(null, false, "Video details could not be loaded.");
        }

        _async.Post(() =>
        {
            if (currentGen != _generation)
                return;

            if (result is { IsSuccess: true, Details: { } details })
            {
                LoadedDetails = details;
                LoadedError = null;
            }
            else
            {
                LoadedDetails = null;
                LoadedError = string.IsNullOrWhiteSpace(result.StatusMessage)
                    ? "Video details could not be loaded."
                    : result.StatusMessage;
            }

            onCompleted();
        });

        return true;
    }
}