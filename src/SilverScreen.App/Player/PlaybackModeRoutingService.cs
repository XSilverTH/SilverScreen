using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Player;

internal sealed class PlaybackModeRoutingService(
    IPreferencesService preferencesService,
    IPlaybackService externalMpvPlayback,
    IEmbeddedPlayerPresenter embeddedPlayer,
    ILibraryService? libraryService = null,
    INotificationService? notifications = null)
    : IPlaybackModeRoutingService
{
    private static readonly ILogger Logger = Log.ForContext<PlaybackModeRoutingService>();
    public bool HasMedia => embeddedPlayer.HasMedia;
    public bool IsPaused => embeddedPlayer.IsPaused;
    public bool IsEnded => embeddedPlayer.IsEnded;
    public NowPlayingSnapshot NowPlaying => embeddedPlayer.NowPlaying;

    public Task<string> PlayAsync(PlaybackRequest request)
    {
        var resolved = ResolveLibraryCopies(request);
        var backend = preferencesService.GetPreferences().PlaybackBackendKind;
        Logger.Debug("Starting playback for video using {Backend}", backend);
        return backend == PlaybackBackendKind.Embedded
            ? embeddedPlayer.PresentAsync(resolved)
            : externalMpvPlayback.PlayAsync(resolved);
    }

    public event EventHandler? PlaybackStateChanged
    {
        add => embeddedPlayer.PlaybackStateChanged += value;
        remove => embeddedPlayer.PlaybackStateChanged -= value;
    }

    public Task TogglePauseAsync()
    {
        return embeddedPlayer.TogglePauseAsync();
    }

    public Task NextAsync()
    {
        return embeddedPlayer.NextAsync();
    }

    public Task StopAsync()
    {
        return embeddedPlayer.StopAsync();
    }

    /// <summary>
    ///     Plays through whichever backend is NOT currently configured, so "open in alternate
    ///     player" stays a single decision point beside <see cref="PlayAsync" />.
    /// </summary>
    public Task<string> PlayAlternateAsync(PlaybackRequest request)
    {
        var resolved = ResolveLibraryCopies(request);
        var backend = preferencesService.GetPreferences().PlaybackBackendKind;
        Logger.Debug("Starting playback for video with alternate {Backend}", backend);
        return backend == PlaybackBackendKind.Embedded
            ? externalMpvPlayback.PlayAsync(resolved)
            : embeddedPlayer.PresentAsync(resolved);
    }

    private PlaybackRequest ResolveLibraryCopies(PlaybackRequest request)
    {
        var resolved = ResolveLibraryCopies(request, libraryService, out var startEntry);
        if (startEntry is not null &&
            QualityMismatchHelper.TryGetMismatchMessage(startEntry, preferencesService.GetPreferences().Quality,
                out var mismatchMessage))
            notifications?.ShowToast(mismatchMessage);
        return resolved;
    }

    internal static PlaybackRequest ResolveLibraryCopies(
        PlaybackRequest request,
        ILibraryService? libraryService,
        out LibraryEntry? startEntry)
    {
        startEntry = null;
        if (libraryService is null || request.Videos.IsDefaultOrEmpty)
            return request;

        var updated = new VideoSummary[request.Videos.Length];
        var changed = false;

        for (var i = 0; i < request.Videos.Length; i++)
        {
            var video = request.Videos[i];
            var entry = libraryService.TryGetPlayableEntry(video.Id);
            if (i == request.EffectiveStartIndex)
                startEntry = entry;

            if (string.IsNullOrWhiteSpace(video.LocalFilePath) && entry is not null)
            {
                updated[i] = entry.ToPlayableVideoSummary(libraryService.LibraryDirectory);
                changed = true;
            }
            else
            {
                updated[i] = video;
            }
        }

        return changed ? request with { Videos = [.. updated] } : request;
    }
}