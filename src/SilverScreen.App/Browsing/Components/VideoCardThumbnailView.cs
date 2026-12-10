using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;

namespace SilverScreen.Browsing.Components;

[View(Composable = true)]
public sealed partial class VideoCardThumbnailView(
    IThumbnailService thumbnails,
    ILibraryService? library = null)
    : View<Overlay, VideoSummary>
{
    private const int CardWidth = 336, ThumbnailHeight = 189;
    private static readonly ILogger Logger = Log.ForContext<VideoCardThumbnailView>();
    private static readonly SemaphoreSlim DecodeSemaphore = new(4, 4);

    protected override void OnInitialized()
    {
        if (library is not null)
        {
            library.LibraryChanged += OnLibraryChanged;
            Lifetime.OnRetire(() => library.LibraryChanged -= OnLibraryChanged);
        }
    }

    protected override void OnViewModelBound()
    {
        var video = ViewModel;
        Duration.SetText(VideoCardFormatting.FormatDuration(video.Duration));
        ThumbnailPicture.AlternativeText = $"{video.Title} thumbnail";

        var fraction = video.PlaybackProgress?.WatchedFraction;
        WatchedProgress.SetVisible(fraction is > 0);
        WatchedProgress.Fraction = fraction is > 0 ? fraction.Value : 0;

        UpdateDownloadedPill(video.Id);

        ThumbnailStack.VisibleChildName = "placeholder";
        Bind(ThumbnailPicture, p => p.Paintable)
            .FromAsync(ct => LoadThumbnailAsync(video, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                    ThumbnailStack.VisibleChildName =
                        ThumbnailPicture.Paintable is not null ? "picture" : "placeholder";
            });

        BindingLifetime.OnRetire(() =>
        {
            ThumbnailStack.VisibleChildName = "placeholder";
            Duration.SetText(string.Empty);
            WatchedProgress.SetVisible(false);
            DownloadedPill.SetVisible(false);
        });
    }

    private async Task<Paintable?> LoadThumbnailAsync(VideoSummary video, CancellationToken ct)
    {
        try
        {
            var localThumbPath = library?.TryGetThumbnailPath(video.Id);
            if (string.IsNullOrWhiteSpace(localThumbPath))
            {
                var result = await thumbnails.GetThumbnailAsync(video, ct).ConfigureAwait(false);
                if (result is null)
                    return null;
                localThumbPath = result.LocalPath;
            }

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(
                localThumbPath, CardWidth, ThumbnailHeight, ct, DecodeSemaphore).ConfigureAwait(false);
            if (pixbuf is null)
                return null;

            return Texture.NewForPixbuf(pixbuf);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load thumbnail for video");
            return null;
        }
    }

    private void UpdateDownloadedPill(string videoId)
    {
        DownloadedPill.SetVisible(library?.ContainsPlayable(videoId) == true);
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(() =>
        {
            if (TryGetViewModel(out var video))
                UpdateDownloadedPill(video.Id);
        });
    }
}