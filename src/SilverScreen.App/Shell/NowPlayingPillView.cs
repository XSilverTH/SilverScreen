using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Shell;

/// <summary>
///     Floating bottom-center now-playing mini-player pill displayed while embedded playback
///     continues in the background outside the player page.
/// </summary>
[View(Composable = true)]
public sealed partial class NowPlayingPillView(
    IPlaybackModeRoutingService playback,
    INavigationService navigationService,
    IPreferencesService preferences,
    IThumbnailService thumbnails)
    : View<Revealer>
{
    private const int ThumbnailDecodeWidth = 96;
    private const int ThumbnailDecodeHeight = 54;
    private static readonly ILogger Logger = Log.ForContext<NowPlayingPillView>();
    private string? _loadedThumbnailKey;
    private CancellationTokenSource? _thumbnailCts;

    private Texture? _thumbnailTexture;

    protected override void OnInitialized()
    {
        playback.PlaybackStateChanged += OnStateChanged;
        navigationService.PageChanged += OnStateChanged;
        Root.BindAutoHideRevealer(Lifetime, syncViewHost: true);

        Lifetime.OnRetire(() =>
        {
            CancelThumbnailLoad();
            playback.PlaybackStateChanged -= OnStateChanged;
            navigationService.PageChanged -= OnStateChanged;
            ThumbnailPicture.SetPaintable(null);
            _thumbnailTexture?.Dispose();
            _thumbnailTexture = null;
        });

        UpdateState();
    }

    private void OnReturnButtonClicked()
    {
        navigationService.NavigateToPlayer();
        if (preferences.GetPreferences().OpenInFullscreen && Root.GetRoot() is Window window)
            window.Fullscreen();
    }

    private void OnToggleButtonClicked()
    {
        playback.TogglePauseAsync().FireAndForget(Logger);
    }

    private void OnNextButtonClicked()
    {
        playback.NextAsync().FireAndForget(Logger);
    }

    private void OnCloseButtonClicked()
    {
        playback.StopAsync().FireAndForget(Logger);
    }

    private void OnStateChanged(object? sender, EventArgs e) => ViewAsync.Post(UpdateState);

    private void UpdateState()
    {
        if (IsRetired)
            return;

        var snapshot = playback.NowPlaying;
        var show = snapshot.HasMedia && navigationService.CurrentPage != NavigationPage.Player;

        if (!snapshot.HasMedia)
            ClearThumbnail();

        if (!show)
        {
            Root.SetHostVisible(Root.ChildRevealed, syncCanTarget: false);
            Root.CanTarget = false;
            if (Root.GetParent() is ViewHost hiddenHost) hiddenHost.CanTarget = false;
            Root.RevealChild = false;
            return;
        }

        Root.SetHostVisible(true, syncCanTarget: true);
        Root.RevealChild = true;

        var video = snapshot.Video;
        var title = !string.IsNullOrWhiteSpace(video?.Title) ? video.Title : "Now Playing";
        TitleLabel.SetText(title);
        SubtitleLabel.SetText(FormatSubtitle(snapshot));
        ReturnButton.TooltipText = $"Return to Player — {title}";
        ThumbnailPicture.AlternativeText = $"{title} thumbnail";

        BufferingScrim.Visible = snapshot.IsBuffering;
        NextButton.Visible = snapshot.CanGoNext;

        if (snapshot.IsEnded)
        {
            ToggleButton.IconName = "view-refresh-symbolic";
            ToggleButton.TooltipText = "Restart";
        }
        else if (snapshot.IsPaused)
        {
            ToggleButton.IconName = "media-playback-start-symbolic";
            ToggleButton.TooltipText = "Play";
        }
        else
        {
            ToggleButton.IconName = "media-playback-pause-symbolic";
            ToggleButton.TooltipText = "Pause";
        }

        ProgressBar.Visible = snapshot.IsLive || snapshot.Duration > TimeSpan.Zero;
        ProgressBar.Fraction = snapshot.IsLive ? 1.0 : snapshot.ProgressFraction;
        ProgressBar.SetCssClass("now-playing-pill-progress-live", snapshot.IsLive);

        UpdateThumbnail(video);
    }

    private static string FormatSubtitle(NowPlayingSnapshot snapshot)
    {
        var channel = snapshot.Video?.DisplayChannelName;
        var hasChannel = !string.IsNullOrWhiteSpace(channel);

        if (snapshot.IsLive)
        {
            var liveLabel = snapshot.Video?.ConcurrentViewers is { } viewers and > 0
                ? $"Live · {PresentationFormatting.FormatCompactNumber(viewers)}"
                : "Live";
            return hasChannel ? $"{channel} · {liveLabel}" : liveLabel;
        }

        if (snapshot.Video?.BroadcastState == VideoBroadcastState.Upcoming &&
            snapshot.Video.ScheduledStartTime is { } scheduled)
        {
            var timeStr = scheduled.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture);
            return hasChannel ? $"{channel} · {timeStr}" : timeStr;
        }

        if (snapshot.Duration > TimeSpan.Zero)
        {
            var timing =
                $"{PlayerTimelineState.FormatTime(snapshot.Position)} / {PlayerTimelineState.FormatTime(snapshot.Duration)}";
            return hasChannel ? $"{channel} · {timing}" : timing;
        }

        return hasChannel ? channel! : string.Empty;
    }

    private void UpdateThumbnail(VideoSummary? video)
    {
        if (video is null)
        {
            ClearThumbnail();
            return;
        }

        var key = $"{video.Id}|{video.ThumbnailUrl}|{video.LocalFilePath}";
        if (string.Equals(_loadedThumbnailKey, key, StringComparison.Ordinal))
            return;

        _loadedThumbnailKey = key;
        CancelThumbnailLoad();
        MediaStackState.Reset(ThumbnailStack, true);
        ThumbnailPicture.SetPaintable(null);

        var cts = new CancellationTokenSource();
        _thumbnailCts = cts;
        LoadThumbnailAsync(video, key, cts.Token).FireAndForget(Logger);
    }

    private async Task LoadThumbnailAsync(VideoSummary video, string key, CancellationToken ct)
    {
        try
        {
            var texture = await ImagePixbufLoader.LoadVideoThumbnailTextureAsync(
                    thumbnails, video, ThumbnailDecodeWidth, ThumbnailDecodeHeight, cancellationToken: ct)
                .ConfigureAwait(false);
            ViewAsync.Post(() =>
            {
                if (!ApplyThumbnailResult(key, texture))
                    texture?.Dispose();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load thumbnail for now-playing pill");
            ViewAsync.Post(() => ApplyThumbnailResult(key, null));
        }
    }

    private bool ApplyThumbnailResult(string key, Texture? texture)
    {
        if (IsRetired || !string.Equals(_loadedThumbnailKey, key, StringComparison.Ordinal))
            return false;

        _thumbnailTexture?.Dispose();
        _thumbnailTexture = texture;
        ThumbnailPicture.SetPaintable(texture);
        ThumbnailStack.VisibleChildName = texture is not null
            ? MediaStackState.Picture
            : MediaStackState.Fallback;
        return true;
    }

    private void ClearThumbnail()
    {
        if (_loadedThumbnailKey is null)
            return;

        _loadedThumbnailKey = null;
        CancelThumbnailLoad();
        ThumbnailPicture.SetPaintable(null);
        _thumbnailTexture?.Dispose();
        _thumbnailTexture = null;
        MediaStackState.Reset(ThumbnailStack, true);
    }

    private void CancelThumbnailLoad()
    {
        if (_thumbnailCts is null)
            return;

        _thumbnailCts.Cancel();
        _thumbnailCts.Dispose();
        _thumbnailCts = null;
    }
}