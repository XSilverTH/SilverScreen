using Adw;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using AnimatedImage = Giral.Controls.AnimatedImage;
using Constants = Gdk.Constants;
using Dialog = Adw.Dialog;
using Spinner = Adw.Spinner;

namespace SilverScreen.Browsing.Posts;

[View]
public sealed partial class PostImageDialog(
    IThumbnailService thumbnails,
    INotificationService? notifications = null)
    : View<Dialog>
{
    private const int MaxDecodeWidth = 1920;
    private const int MaxDecodeHeight = 1440;
    private static readonly ILogger Logger = Log.ForContext<PostImageDialog>();

    private readonly List<AnimatedImage> _animations = [];
    private readonly List<Texture> _textures = [];
    private int _currentIndex;
    private IReadOnlyList<YouTubePostImage> _images = [];
    private bool _initialized;
    private CancellationTokenSource? _loadCts;
    private int _pendingIndex;
    private IReadOnlyList<YouTubePostImage>? _pendingImages;

    protected override void OnInitialized()
    {
        _initialized = true;

        var keyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey = OnKeyPressed;
        keyController.OnKeyPressed += onKey;
        Root.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            keyController.OnKeyPressed -= onKey;
            Root.RemoveController(keyController);
            CancelAndReleaseMedia();
        });

        if (_pendingImages is not null)
        {
            var images = _pendingImages;
            var index = _pendingIndex;
            _pendingImages = null;
            ApplyImages(images, index);
        }
    }

    public void BindImages(IReadOnlyList<YouTubePostImage> images, int initialIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (_initialized && !IsRetired)
        {
            ApplyImages(images, initialIndex);
            return;
        }

        _pendingImages = images;
        _pendingIndex = initialIndex;
    }

    private void ApplyImages(IReadOnlyList<YouTubePostImage> images, int initialIndex)
    {
        CancelAndReleaseMedia();

        while (image_carousel_first() is { } child)
            ImageCarousel.Remove(child);

        _images = images;
        _currentIndex = images.Count > 0 ? Math.Clamp(initialIndex, 0, images.Count - 1) : 0;

        if (images.Count == 0)
        {
            UpdateNavigationChrome();
            return;
        }

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        Widget? initialPage = null;
        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            var pageStack = BuildImagePage(image, ct);
            ImageCarousel.Append(pageStack);
            if (i == _currentIndex)
                initialPage = pageStack;
        }

        if (initialPage is not null && _currentIndex > 0)
            ImageCarousel.ScrollTo(initialPage, animate: false);

        IndicatorDots.Visible = images.Count > 1;
        UpdateNavigationChrome();
    }

    private Widget? image_carousel_first()
    {
        return ImageCarousel.GetNPages() > 0 ? ImageCarousel.GetNthPage(0) : null;
    }

    private Stack BuildImagePage(YouTubePostImage image, CancellationToken ct)
    {
        var stack = Stack.New();
        stack.Hexpand = true;
        stack.Vexpand = true;
        stack.TransitionType = StackTransitionType.Crossfade;
        stack.TransitionDuration = 150;

        var spinner = Spinner.New();
        spinner.WidthRequest = 32;
        spinner.HeightRequest = 32;
        spinner.Halign = Align.Center;
        spinner.Valign = Align.Center;
        stack.AddNamed(spinner, MediaStackState.Loading);

        var picture = Picture.New();
        picture.ContentFit = ContentFit.Contain;
        picture.CanShrink = true;
        picture.Hexpand = true;
        picture.Vexpand = true;
        picture.MarginStart = 16;
        picture.MarginEnd = 16;
        picture.MarginTop = 12;
        picture.MarginBottom = 12;
        picture.AlternativeText = "Post image";
        stack.AddNamed(picture, MediaStackState.Picture);

        var fallback = StatusPage.New();
        fallback.IconName = "image-missing-symbolic";
        fallback.Title = "Image unavailable";
        fallback.Description = "Could not load this image.";
        stack.AddNamed(fallback, MediaStackState.Fallback);

        stack.VisibleChildName = MediaStackState.Loading;

        LoadImageIntoPageAsync(image, stack, picture, ct).FireAndForget(Logger);
        return stack;
    }

    private async Task LoadImageIntoPageAsync(
        YouTubePostImage image,
        Stack stack,
        Picture picture,
        CancellationToken ct)
    {
        try
        {
            var url = image.BestFullUrl;
            var cached = await thumbnails.GetThumbnailAsync(url, ct).ConfigureAwait(false);
            if (cached is null && !string.Equals(url, image.Url, StringComparison.Ordinal))
                cached = await thumbnails.GetThumbnailAsync(image.Url, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || IsRetired)
                return;

            if (cached is null)
            {
                ViewAsync.Post(() =>
                {
                    if (!IsRetired && !ct.IsCancellationRequested)
                        stack.VisibleChildName = MediaStackState.Fallback;
                });
                return;
            }

            if (PostFormatting.LooksLikeAnimatedImage(url) ||
                cached.LocalPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                ViewAsync.Post(() => LoadAnimatedIntoPageAsync(cached.LocalPath, stack, picture, ct).FireAndForget(Logger));
                return;
            }

            using var pixbuf = await ImagePixbufLoader
                .DecodeAsync(cached.LocalPath, MaxDecodeWidth, MaxDecodeHeight, ct)
                .ConfigureAwait(false);
            if (ct.IsCancellationRequested || IsRetired)
                return;

            var texture = pixbuf is null ? null : Texture.NewForPixbuf(pixbuf);
            ViewAsync.Post(() =>
            {
                if (IsRetired || ct.IsCancellationRequested)
                {
                    texture?.Dispose();
                    return;
                }

                if (texture is null)
                {
                    stack.VisibleChildName = MediaStackState.Fallback;
                    return;
                }

                _textures.Add(texture);
                picture.SetPaintable(texture);
                stack.VisibleChildName = MediaStackState.Picture;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to load image in lightbox dialog");
            ViewAsync.Post(() =>
            {
                if (!IsRetired && !ct.IsCancellationRequested)
                    stack.VisibleChildName = MediaStackState.Fallback;
            });
        }
    }

    private async Task LoadAnimatedIntoPageAsync(string localPath, Stack stack, Picture picture, CancellationToken ct)
    {
        if (IsRetired || ct.IsCancellationRequested)
            return;

        try
        {
            var animation = new AnimatedImage(picture);
            _animations.Add(animation);
            await animation.LoadAsync(localPath, ct);
            if (IsRetired || ct.IsCancellationRequested)
                return;

            stack.VisibleChildName = MediaStackState.Picture;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Animated image playback failed in lightbox; falling back to static frame");
            using var pixbuf = await ImagePixbufLoader
                .DecodeAsync(localPath, MaxDecodeWidth, MaxDecodeHeight, ct)
                .ConfigureAwait(false);
            if (IsRetired || ct.IsCancellationRequested)
                return;

            var texture = pixbuf is null ? null : Texture.NewForPixbuf(pixbuf);
            ViewAsync.Post(() =>
            {
                if (IsRetired || ct.IsCancellationRequested)
                {
                    texture?.Dispose();
                    return;
                }

                if (texture is null)
                {
                    stack.VisibleChildName = MediaStackState.Fallback;
                    return;
                }

                _textures.Add(texture);
                picture.SetPaintable(texture);
                stack.VisibleChildName = MediaStackState.Picture;
            });
        }
    }

    private void OnCarouselPageChanged(Carousel sender, Carousel.PageChangedSignalArgs args)
    {
        if (IsRetired)
            return;

        _currentIndex = Math.Clamp((int)args.Index, 0, Math.Max(0, _images.Count - 1));
        UpdateNavigationChrome();
    }

    private void OnPreviousClicked()
    {
        StepPage(-1);
    }

    private void OnNextClicked()
    {
        StepPage(1);
    }

    private void StepPage(int delta)
    {
        if (IsRetired || _images.Count <= 1)
            return;

        var target = Math.Clamp(_currentIndex + delta, 0, _images.Count - 1);
        if (target == _currentIndex)
            return;

        var page = ImageCarousel.GetNthPage((uint)target);
        ImageCarousel.ScrollTo(page, animate: true);
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || _images.Count <= 1)
            return false;

        switch (args.Keyval)
        {
            case Constants.KEY_Left:
                StepPage(-1);
                return true;
            case Constants.KEY_Right:
                StepPage(1);
                return true;
            default:
                return false;
        }
    }

    private void UpdateNavigationChrome()
    {
        if (_images.Count > 1)
        {
            DialogTitle.Title = $"Image {_currentIndex + 1} of {_images.Count}";
            Root.Title = DialogTitle.Title;
            PrevImageButton.Visible = _currentIndex > 0;
            NextImageButton.Visible = _currentIndex < _images.Count - 1;
        }
        else
        {
            DialogTitle.Title = "Image";
            Root.Title = "Image";
            PrevImageButton.Visible = false;
            NextImageButton.Visible = false;
        }

        var hasCurrent = _images.Count > 0 && _currentIndex < _images.Count;
        CopyImageLinkButton.Sensitive = hasCurrent;
        OpenImageBrowserButton.Sensitive = hasCurrent;
    }

    private void OnCopyLinkClicked()
    {
        if (_currentIndex < 0 || _currentIndex >= _images.Count)
            return;

        Clipboard.SetText(_images[_currentIndex].BestFullUrl);
        notifications?.ShowToast("Image link copied");
    }

    private async Task OnOpenInBrowserClicked(CancellationToken ct)
    {
        if (_currentIndex < 0 || _currentIndex >= _images.Count)
            return;

        var url = _images[_currentIndex].BestFullUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            Clipboard.SetText(url);
            notifications?.ShowToast("Image link copied");
            return;
        }

        try
        {
            await Launcher.LaunchAsync(uri, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to launch post image URL in browser");
            Clipboard.SetText(url);
            notifications?.ShowToast("Image link copied");
        }
    }

    private void CancelAndReleaseMedia()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        foreach (var animation in _animations)
            animation.Dispose();
        _animations.Clear();

        foreach (var texture in _textures)
            texture.Dispose();
        _textures.Clear();
    }
}
