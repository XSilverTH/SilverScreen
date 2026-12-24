using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Preferences;
using SilverScreen.Player.Timeline;
using Object = GObject.Object;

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

    protected override void OnInitialized()
    {
        playback.PlaybackStateChanged += OnStateChanged;
        navigationService.PageChanged += OnStateChanged;

        SignalHandler<Object, Object.NotifySignalArgs> onChildRevealed = (_, _) => SyncHiddenVisibility();
        Object.NotifySignal.Connect(Root, onChildRevealed, detail: "child-revealed");

        Lifetime.OnRetire(() =>
        {
            CancelThumbnailLoad();
            Object.NotifySignal.Disconnect(Root, onChildRevealed);
            playback.PlaybackStateChanged -= OnStateChanged;
            navigationService.PageChanged -= OnStateChanged;
            ThumbnailPicture.SetPaintable(null);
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

    private void OnStateChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(UpdateState);
    }

    private void SyncHiddenVisibility()
    {
        if (IsRetired || Root.RevealChild || Root.ChildRevealed)
            return;

        Root.Visible = false;
        if (Root.GetParent() is ViewHost host)
            host.Visible = false;
    }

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
            Root.CanTarget = false;
            if (Root.GetParent() is ViewHost hiddenHost)
                hiddenHost.CanTarget = false;
            Root.RevealChild = false;
            SyncHiddenVisibility();
            return;
        }

        if (Root.GetParent() is ViewHost visibleHost)
        {
            visibleHost.Visible = true;
            visibleHost.CanTarget = true;
        }

        Root.Visible = true;
        Root.CanTarget = true;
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

        if (snapshot.IsLive)
        {
            ProgressBar.Visible = true;
            ProgressBar.Fraction = 1.0;
            ProgressBar.AddCssClass("now-playing-pill-progress-live");
        }
        else if (snapshot.Duration > TimeSpan.Zero)
        {
            ProgressBar.Visible = true;
            ProgressBar.Fraction = snapshot.ProgressFraction;
            ProgressBar.RemoveCssClass("now-playing-pill-progress-live");
        }
        else
        {
            ProgressBar.Visible = false;
            ProgressBar.RemoveCssClass("now-playing-pill-progress-live");
        }

        UpdateThumbnail(video);
    }

    private static string FormatSubtitle(NowPlayingSnapshot snapshot)
    {
        var channel = snapshot.Video?.DisplayChannelName;
        var hasChannel = !string.IsNullOrWhiteSpace(channel);

        if (snapshot.IsLive)
            return hasChannel ? $"{channel} · Live" : "Live";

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
            var result = await thumbnails.GetThumbnailAsync(video, ct).ConfigureAwait(false);
            if (result is null || ct.IsCancellationRequested)
            {
                ViewAsync.Post(() => ApplyThumbnailResult(key, null));
                return;
            }

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(
                result.LocalPath, ThumbnailDecodeWidth, ThumbnailDecodeHeight, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;

            var texture = pixbuf is null ? null : Texture.NewForPixbuf(pixbuf);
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
