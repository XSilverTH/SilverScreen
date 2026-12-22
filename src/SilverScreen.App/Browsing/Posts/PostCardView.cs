using Adw;
using Cairo;
using Gdk;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Pango;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Queue;
using SilverScreen.Player.RichText;
using SilverScreen.Shell.Navigation;
using AnimatedImage = Giral.Controls.AnimatedImage;
using Spinner = Adw.Spinner;
using WrapMode = Pango.WrapMode;

namespace SilverScreen.Browsing.Posts;

[View(Composable = true)]
public sealed partial class PostCardView(
    IPostInteractionHandler interactions,
    IThumbnailService thumbnails,
    INavigationService navigation,
    IPlaybackModeRoutingService playback,
    IQueueService queue,
    INotificationService? notifications = null)
    : View<Bin, PostCardState>
{
    private const int AvatarSize = 40;
    private const int SharedAvatarSize = 26;
    private const int PollThumbSize = 48;
    private const int EmbeddedThumbWidth = 200;
    private const int EmbeddedThumbHeight = 112;
    private const int MaxSingleImageHeight = 480;
    private const int MinSingleImageHeight = 180;
    private const int GalleryHeight = 420;
    private const int InlineDecodeWidth = 960;
    private const int InlineDecodeHeight = 720;

    private static readonly ILogger Logger = Log.ForContext<PostCardView>();

    private readonly List<AnimatedImage> _attachmentAnimations = [];
    private readonly List<Action> _attachmentCleanup = [];
    private readonly List<Texture> _attachmentTextures = [];

    private CancellationTokenSource? _attachmentCts;
    private CancellationTokenSource? _avatarCts;
    private Texture? _avatarTexture;
    private string? _boundAttachmentSignature;
    private string? _boundAvatarUrl;
    private string? _boundPostId;
    private bool _isBodyExpanded;

    protected override void OnInitialized()
    {
        Lifetime.OnRetire(() =>
        {
            CancelAndReleaseAvatar();
            ClearAttachmentWidgets();
        });
    }

    protected override void OnViewModelBound()
    {
        if (!TryGetViewModel(out var state) || state is null)
            return;

        var post = state.Post;
        var isNewPost = !string.Equals(_boundPostId, post.Id, StringComparison.Ordinal);

        if (isNewPost)
        {
            _boundPostId = post.Id;
            _isBodyExpanded = state.IsDetailView;
        }
        else if (state.IsDetailView)
        {
            _isBodyExpanded = true;
        }

        ApplyHeader(state);
        ApplyBody(state);
        ApplyAttachment(state, isNewPost);
        ApplyActions(state);
    }

    private void ApplyHeader(PostCardState state)
    {
        var post = state.Post;

        PostAuthorLabel.SetText(post.AuthorName);
        PostVerifiedIcon.Visible = post.AuthorIsVerified;

        var published = PostFormatting.FormatPublishedLine(post);
        var hasPublished = !string.IsNullOrWhiteSpace(published);
        PostPublishedDot.Visible = hasPublished;
        PostPublishedLabel.Visible = hasPublished;
        if (hasPublished)
            PostPublishedLabel.SetText(published);

        PostMembersBadge.Visible = post.IsMembersOnly;

        var canOpenAuthor = post.HasNavigableAuthor && !state.IsOnAuthorChannel;
        PostAuthorButton.CanTarget = canOpenAuthor;
        PostAuthorButton.Focusable = canOpenAuthor;
        PostAuthorButton.TooltipText = canOpenAuthor ? $"Open {post.AuthorName}" : string.Empty;

        MenuGoChannelButton.Visible = canOpenAuthor;
        MenuChannelSeparator.Visible = canOpenAuthor;

        UpdateAvatar(post.AuthorAvatarUrl);
    }

    private void UpdateAvatar(string? avatarUrl)
    {
        if (string.Equals(_boundAvatarUrl, avatarUrl, StringComparison.Ordinal))
            return;

        CancelAndReleaseAvatar();
        _boundAvatarUrl = avatarUrl;

        if (string.IsNullOrWhiteSpace(avatarUrl))
        {
            PostAvatarStack.VisibleChildName = MediaStackState.Fallback;
            return;
        }

        PostAvatarStack.VisibleChildName = MediaStackState.Loading;
        _avatarCts = new CancellationTokenSource();
        var ct = _avatarCts.Token;

        LoadAvatarAsync(avatarUrl, ct).FireAndForget(Logger);
    }

    private async Task LoadAvatarAsync(string avatarUrl, CancellationToken ct)
    {
        try
        {
            var result = await thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || IsRetired)
                return;

            if (result is null)
            {
                ViewAsync.Post(() =>
                {
                    if (!IsRetired && !ct.IsCancellationRequested)
                        PostAvatarStack.VisibleChildName = MediaStackState.Fallback;
                });
                return;
            }

            using var pixbuf = await ImagePixbufLoader
                .DecodeAsync(result.LocalPath, AvatarSize, AvatarSize, ct)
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

                _avatarTexture?.Dispose();
                _avatarTexture = texture;
                PostAvatarPicture.SetPaintable(texture);
                PostAvatarStack.VisibleChildName = texture is not null
                    ? MediaStackState.Picture
                    : MediaStackState.Fallback;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to load post author avatar");
            ViewAsync.Post(() =>
            {
                if (!IsRetired && !ct.IsCancellationRequested)
                    PostAvatarStack.VisibleChildName = MediaStackState.Fallback;
            });
        }
    }

    private void ApplyBody(PostCardState state)
    {
        var post = state.Post;
        var hasText = !string.IsNullOrWhiteSpace(post.Text);
        PostBodyContainer.Visible = hasText;
        if (!hasText)
            return;

        var collapsible = !state.IsDetailView && PostFormatting.ShouldCollapseBody(post.Text);
        var collapsed = collapsible && !_isBodyExpanded;

        var markup = PostFormatting.BuildBodyMarkup(post, collapsed);
        try
        {
            PostBodyLabel.SetMarkup(markup);
        }
        catch (Exception)
        {
            PostBodyLabel.SetText(collapsed ? PostFormatting.BuildCollapsedPreview(post.Text) : post.Text);
        }

        PostReadMoreButton.Visible = collapsible;
        PostReadMoreButton.Label = collapsed ? "Read more" : "Show less";
    }

    private void ApplyActions(PostCardState state)
    {
        var post = state.Post;

        // Like button
        PostLikeIcon.SetFromResource(post.IsLiked
            ? "/giral/SilverScreen/Assets/liked-symbolic.svg"
            : "/giral/SilverScreen/Assets/like-symbolic.svg");
        if (post.IsLiked)
            PostLikeButton.AddCssClass("accent");
        else
            PostLikeButton.RemoveCssClass("accent");
        PostLikeButton.TooltipText = post.IsLiked ? "Remove like" : "Like post";
        PostLikeButton.Sensitive = !state.IsMutatingVote;

        var likeText = PostFormatting.FormatCompactCount(post.LikeCount);
        PostLikeCountLabel.Visible = !string.IsNullOrEmpty(likeText);
        if (!string.IsNullOrEmpty(likeText))
            PostLikeCountLabel.SetText(likeText);

        // Dislike button
        PostDislikeIcon.SetFromResource(post.IsDisliked
            ? "/giral/SilverScreen/Assets/disliked-symbolic.svg"
            : "/giral/SilverScreen/Assets/dislike-symbolic.svg");
        if (post.IsDisliked)
            PostDislikeButton.AddCssClass("accent");
        else
            PostDislikeButton.RemoveCssClass("accent");
        PostDislikeButton.TooltipText = post.IsDisliked ? "Remove dislike" : "Dislike post";
        PostDislikeButton.Sensitive = !state.IsMutatingVote;

        // Comments button
        var commentCountText = PostFormatting.FormatCompactCount(post.CommentCount);
        PostCommentsCountLabel.SetText(string.IsNullOrEmpty(commentCountText) ? "Comments" : commentCountText);
        PostCommentsButton.Visible = true;
        if (state.IsCommentsOpen)
            PostCommentsButton.AddCssClass("accent");
        else
            PostCommentsButton.RemoveCssClass("accent");
        PostCommentsButton.TooltipText = state.IsCommentsOpen ? "Hide comments" : "View comments";
    }

    private void ApplyAttachment(PostCardState state, bool isNewPost)
    {
        var attachment = state.Post.Attachment;
        if (attachment is null)
        {
            if (_boundAttachmentSignature is not null)
                ClearAttachmentWidgets();
            PostAttachmentContainer.Visible = false;
            return;
        }

        // Preserve images & carousels when only like/dislike state changed on the same post
        var signature = ComputeAttachmentSignature(state.Post.Id, attachment, state.IsMutatingPoll);
        if (!isNewPost && string.Equals(_boundAttachmentSignature, signature, StringComparison.Ordinal))
        {
            PostAttachmentContainer.Visible = true;
            return;
        }

        ClearAttachmentWidgets();
        _boundAttachmentSignature = signature;
        _attachmentCts = new CancellationTokenSource();
        var ct = _attachmentCts.Token;

        Widget? built = attachment switch
        {
            ImagePostAttachment image => BuildSingleImageWidget(image, ct),
            MultiImagePostAttachment multi => BuildMultiImageGalleryWidget(multi, ct),
            PollPostAttachment poll => BuildPollWidget(state.Post.Id, poll, state.IsMutatingPoll, ct),
            QuizPostAttachment quiz => BuildQuizWidget(state.Post.Id, quiz, state.IsMutatingPoll),
            VideoPostAttachment video => BuildEmbeddedVideoWidget(video.Video, ct),
            PlaylistPostAttachment playlist => BuildEmbeddedPlaylistWidget(playlist, ct),
            SharedPostAttachment shared => BuildSharedPostWidget(shared.OriginalPost, ct),
            UnknownPostAttachment => BuildUnknownAttachmentWidget(state.Post.Url),
            _ => null
        };

        if (built is null)
        {
            PostAttachmentContainer.Visible = false;
            return;
        }

        PostAttachmentContainer.Append(built);
        PostAttachmentContainer.Visible = true;
    }

    private static string ComputeAttachmentSignature(
        string postId,
        YouTubePostAttachment attachment,
        bool isMutatingPoll)
    {
        return attachment switch
        {
            ImagePostAttachment img => $"img:{postId}:{img.Image.Url}",
            MultiImagePostAttachment multi => $"multi:{postId}:{multi.Images.Count}:{multi.Images.FirstOrDefault()?.Url}",
            VideoPostAttachment vid => $"vid:{postId}:{vid.Video.Id}",
            PlaylistPostAttachment pl => $"pl:{postId}:{pl.PlaylistId}",
            SharedPostAttachment sh => $"sh:{postId}:{sh.OriginalPost.Id}",
            UnknownPostAttachment u => $"unk:{postId}:{u.RendererName}",
            // Polls & quizzes rebuild cleanly whenever choices/votes or busy state change
            PollPostAttachment poll => $"poll:{postId}:{isMutatingPoll}:{poll.GetHashCode()}",
            QuizPostAttachment quiz => $"quiz:{postId}:{isMutatingPoll}:{quiz.GetHashCode()}",
            _ => $"{postId}:{attachment.GetHashCode()}"
        };
    }

    private Widget BuildSingleImageWidget(ImagePostAttachment attachment, CancellationToken ct)
    {
        var image = attachment.Image;
        var targetHeight = EstimateDisplayHeight(image);

        var frame = Overlay.New();
        frame.Hexpand = true;
        frame.Overflow = Overflow.Hidden;
        frame.AddCssClass("post-media-frame");

        var sizer = Bin.New();
        sizer.HeightRequest = targetHeight;
        sizer.Hexpand = true;
        frame.SetChild(sizer);

        var stack = CreateImageStack(image, ct);
        frame.AddOverlay(stack);

        AttachClickGesture(frame, () => OpenLightbox([image], 0));
        return frame;
    }

    private Widget BuildMultiImageGalleryWidget(MultiImagePostAttachment attachment, CancellationToken ct)
    {
        var images = attachment.Images;
        var wrapper = Box.New(Orientation.Vertical, 8);
        wrapper.Hexpand = true;

        var overlay = Overlay.New();
        overlay.Hexpand = true;
        overlay.Overflow = Overflow.Hidden;
        overlay.AddCssClass("post-media-frame");

        var sizer = Bin.New();
        sizer.HeightRequest = GalleryHeight;
        sizer.Hexpand = true;
        overlay.SetChild(sizer);

        var carousel = Carousel.New();
        carousel.Hexpand = true;
        carousel.Vexpand = true;
        carousel.AllowMouseDrag = true;
        carousel.AllowScrollWheel = false;
        carousel.Interactive = true;

        for (var i = 0; i < images.Count; i++)
        {
            var capturedIndex = i;
            var pageStack = CreateImageStack(images[i], ct);
            AttachClickGesture(pageStack, () => OpenLightbox(images, capturedIndex));
            carousel.Append(pageStack);
        }

        overlay.AddOverlay(carousel);

        var counterLabel = Label.New($"1 / {images.Count}");
        counterLabel.Halign = Align.End;
        counterLabel.Valign = Align.Start;
        counterLabel.MarginTop = 10;
        counterLabel.MarginEnd = 10;
        counterLabel.CanTarget = false;
        counterLabel.AddCssClass("post-gallery-counter");
        overlay.AddOverlay(counterLabel);

        var prevButton = Button.NewFromIconName("go-previous-symbolic");
        prevButton.TooltipText = "Previous image";
        prevButton.Halign = Align.Start;
        prevButton.Valign = Align.Center;
        prevButton.MarginStart = 10;
        prevButton.Visible = false;
        prevButton.AddCssClass("osd");
        prevButton.AddCssClass("circular");
        prevButton.AddCssClass("post-gallery-nav-button");
        overlay.AddOverlay(prevButton);

        var nextButton = Button.NewFromIconName("go-next-symbolic");
        nextButton.TooltipText = "Next image";
        nextButton.Halign = Align.End;
        nextButton.Valign = Align.Center;
        nextButton.MarginEnd = 10;
        nextButton.Visible = images.Count > 1;
        nextButton.AddCssClass("osd");
        nextButton.AddCssClass("circular");
        nextButton.AddCssClass("post-gallery-nav-button");
        overlay.AddOverlay(nextButton);

        var currentIndex = 0;
        SignalHandler<Carousel, Carousel.PageChangedSignalArgs> onPageChanged = (_, args) =>
        {
            currentIndex = Math.Clamp((int)args.Index, 0, Math.Max(0, images.Count - 1));
            counterLabel.SetText($"{currentIndex + 1} / {images.Count}");
            prevButton.Visible = currentIndex > 0;
            nextButton.Visible = currentIndex < images.Count - 1;
        };
        carousel.OnPageChanged += onPageChanged;

        SignalHandler<Button> onPrev = (_, _) =>
        {
            if (currentIndex <= 0) return;
            var target = carousel.GetNthPage((uint)(currentIndex - 1));
            carousel.ScrollTo(target, animate: true);
        };
        prevButton.OnClicked += onPrev;

        SignalHandler<Button> onNext = (_, _) =>
        {
            if (currentIndex >= images.Count - 1) return;
            var target = carousel.GetNthPage((uint)(currentIndex + 1));
            carousel.ScrollTo(target, animate: true);
        };
        nextButton.OnClicked += onNext;

        _attachmentCleanup.Add(() =>
        {
            carousel.OnPageChanged -= onPageChanged;
            prevButton.OnClicked -= onPrev;
            nextButton.OnClicked -= onNext;
        });

        wrapper.Append(overlay);

        if (images.Count > 1)
        {
            var dots = CarouselIndicatorDots.New();
            dots.Carousel = carousel;
            dots.Halign = Align.Center;
            wrapper.Append(dots);
        }

        return wrapper;
    }

    private Stack CreateImageStack(YouTubePostImage image, CancellationToken ct)
    {
        var stack = Stack.New();
        stack.Hexpand = true;
        stack.Vexpand = true;
        stack.TransitionType = StackTransitionType.Crossfade;
        stack.TransitionDuration = 150;

        var skeleton = Bin.New();
        skeleton.Hexpand = true;
        skeleton.Vexpand = true;
        skeleton.AddCssClass("media-skeleton");
        stack.AddNamed(skeleton, MediaStackState.Loading);

        var picture = Picture.New();
        picture.ContentFit = ContentFit.Contain;
        picture.CanShrink = true;
        picture.Hexpand = true;
        picture.Vexpand = true;
        picture.AlternativeText = "Post image";
        stack.AddNamed(picture, MediaStackState.Picture);

        var fallbackIcon = Image.NewFromIconName("image-missing-symbolic");
        fallbackIcon.PixelSize = 32;
        fallbackIcon.Halign = Align.Center;
        fallbackIcon.Valign = Align.Center;
        fallbackIcon.AddCssClass("media-fallback-icon");
        stack.AddNamed(fallbackIcon, MediaStackState.Fallback);

        stack.VisibleChildName = MediaStackState.Loading;
        LoadAttachmentImageAsync(image.Url, stack, picture, InlineDecodeWidth, InlineDecodeHeight, allowAnimation: true, ct)
            .FireAndForget(Logger);

        return stack;
    }

    private Widget BuildPollWidget(
        string postId,
        PollPostAttachment poll,
        bool isMutating,
        CancellationToken ct)
    {
        var container = Box.New(Orientation.Vertical, 8);
        container.Hexpand = true;
        container.AddCssClass("post-poll-box");

        var showResults = poll.HasVisibleResults;

        foreach (var choice in poll.Choices.AsSpan())
        {
            var capturedChoice = choice;
            var button = Button.New();
            button.Hexpand = true;
            button.Overflow = Overflow.Hidden;
            button.Sensitive = !isMutating;
            button.AddCssClass("post-poll-option");
            if (choice.IsSelected)
                button.AddCssClass("post-poll-selected");

            var overlay = Overlay.New();
            overlay.Hexpand = true;

            var fraction = showResults && choice.VoteRatio is { } ratio ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
            var fillKind = choice.IsSelected ? PollFillKind.Selected : PollFillKind.Neutral;
            var fillBar = CreatePollFillArea(fraction, fillKind);
            overlay.SetChild(fillBar);

            var content = Box.New(Orientation.Horizontal, 10);
            content.Hexpand = true;
            content.Valign = Align.Center;
            content.AddCssClass("post-poll-option-content");

            if (poll.IsImagePoll && !string.IsNullOrWhiteSpace(choice.ImageUrl))
            {
                var thumbStack = CreateSmallImageStack(choice.ImageUrl, PollThumbSize, PollThumbSize,
                    "post-poll-image-thumb", ct);
                content.Append(thumbStack);
            }

            var textLabel = Label.New(choice.Text);
            textLabel.Xalign = 0;
            textLabel.Hexpand = true;
            textLabel.Wrap = true;
            textLabel.WrapMode = WrapMode.WordChar;
            textLabel.AddCssClass("post-poll-choice-label");
            content.Append(textLabel);

            if (choice.IsSelected)
            {
                var checkIcon = Image.NewFromIconName("object-select-symbolic");
                checkIcon.PixelSize = 16;
                checkIcon.Valign = Align.Center;
                checkIcon.AddCssClass("post-poll-selected-icon");
                content.Append(checkIcon);
            }

            if (showResults)
            {
                var pct = PostFormatting.FormatPercentage(choice.VoteRatio, choice.VotePercentage);
                if (!string.IsNullOrEmpty(pct))
                {
                    var pctLabel = Label.New(pct);
                    pctLabel.Valign = Align.Center;
                    pctLabel.AddCssClass("caption");
                    pctLabel.AddCssClass("post-poll-percent");
                    content.Append(pctLabel);
                }
            }

            overlay.AddOverlay(content);
            overlay.SetMeasureOverlay(content, true);
            button.SetChild(overlay);

            SignalHandler<Button> onClicked = (_, _) =>
            {
                if (capturedChoice.IsSelected)
                    interactions.UnvotePollAsync(postId).FireAndForget(Logger);
                else
                    interactions.VotePollAsync(postId, capturedChoice.Index).FireAndForget(Logger);
            };
            button.OnClicked += onClicked;
            _attachmentCleanup.Add(() => button.OnClicked -= onClicked);

            container.Append(button);
        }

        var footerRow = Box.New(Orientation.Horizontal, 8);
        footerRow.Valign = Align.Center;

        var votesText = PostFormatting.FormatVotesLine(poll.TotalVotes, poll.TotalVotesText);
        if (!string.IsNullOrEmpty(votesText))
        {
            var votesLabel = Label.New(votesText);
            votesLabel.Xalign = 0;
            votesLabel.AddCssClass("caption");
            votesLabel.AddCssClass("dim-label");
            footerRow.Append(votesLabel);
        }

        if (isMutating)
        {
            var spinner = Spinner.New();
            spinner.WidthRequest = 14;
            spinner.HeightRequest = 14;
            spinner.Valign = Align.Center;
            footerRow.Append(spinner);
        }

        if (footerRow.GetFirstChild() is not null)
            container.Append(footerRow);

        return container;
    }

    private Widget BuildQuizWidget(string postId, QuizPostAttachment quiz, bool isMutating)
    {
        var container = Box.New(Orientation.Vertical, 8);
        container.Hexpand = true;
        container.AddCssClass("post-poll-box");

        var isAnswered = quiz.IsAnswered;

        foreach (var choice in quiz.Choices.AsSpan())
        {
            var capturedChoice = choice;
            var button = Button.New();
            button.Hexpand = true;
            button.Overflow = Overflow.Hidden;
            button.Sensitive = !isMutating && (!isAnswered || choice.CanSelect);
            button.AddCssClass("post-poll-option");

            if (isAnswered && choice.IsCorrect == true)
                button.AddCssClass("post-quiz-correct");
            else if (choice.IsSelected && choice.IsCorrect == false)
                button.AddCssClass("post-quiz-wrong");
            else if (choice.IsSelected)
                button.AddCssClass("post-poll-selected");

            var overlay = Overlay.New();
            overlay.Hexpand = true;

            var fraction = isAnswered && choice.VoteRatio is { } ratio ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
            var fillKind = isAnswered && choice.IsCorrect == true
                ? PollFillKind.Correct
                : choice.IsSelected && choice.IsCorrect == false
                    ? PollFillKind.Wrong
                    : choice.IsSelected
                        ? PollFillKind.Selected
                        : PollFillKind.Neutral;
            var fillBar = CreatePollFillArea(fraction, fillKind);
            overlay.SetChild(fillBar);

            var content = Box.New(Orientation.Horizontal, 10);
            content.Hexpand = true;
            content.Valign = Align.Center;
            content.AddCssClass("post-poll-option-content");

            var textLabel = Label.New(choice.Text);
            textLabel.Xalign = 0;
            textLabel.Hexpand = true;
            textLabel.Wrap = true;
            textLabel.WrapMode = WrapMode.WordChar;
            textLabel.AddCssClass("post-poll-choice-label");
            content.Append(textLabel);

            if (isAnswered && choice.IsCorrect == true)
            {
                var icon = Image.NewFromIconName("emblem-ok-symbolic");
                icon.PixelSize = 16;
                icon.Valign = Align.Center;
                icon.AddCssClass("post-quiz-correct-icon");
                content.Append(icon);
            }
            else if (choice.IsSelected && choice.IsCorrect == false)
            {
                var icon = Image.NewFromIconName("window-close-symbolic");
                icon.PixelSize = 16;
                icon.Valign = Align.Center;
                icon.AddCssClass("post-quiz-wrong-icon");
                content.Append(icon);
            }

            if (isAnswered)
            {
                var pct = PostFormatting.FormatPercentage(choice.VoteRatio, choice.VotePercentage);
                if (!string.IsNullOrEmpty(pct))
                {
                    var pctLabel = Label.New(pct);
                    pctLabel.Valign = Align.Center;
                    pctLabel.AddCssClass("caption");
                    pctLabel.AddCssClass("post-poll-percent");
                    content.Append(pctLabel);
                }
            }

            overlay.AddOverlay(content);
            overlay.SetMeasureOverlay(content, true);
            button.SetChild(overlay);

            SignalHandler<Button> onClicked = (_, _) =>
            {
                interactions.AnswerQuizAsync(postId, capturedChoice.Index).FireAndForget(Logger);
            };
            button.OnClicked += onClicked;
            _attachmentCleanup.Add(() => button.OnClicked -= onClicked);

            container.Append(button);
        }

        if (isAnswered && quiz.Explanation is { } explanation && !string.IsNullOrWhiteSpace(explanation))
        {
            var explanationBox = Box.New(Orientation.Vertical, 4);
            explanationBox.AddCssClass("post-quiz-explanation");

            var heading = Label.New("Explanation");
            heading.Xalign = 0;
            heading.AddCssClass("caption-heading");
            explanationBox.Append(heading);

            var body = Label.New(explanation);
            body.Xalign = 0;
            body.Wrap = true;
            body.WrapMode = WrapMode.WordChar;
            body.AddCssClass("caption");
            body.AddCssClass("dim-label");
            explanationBox.Append(body);

            container.Append(explanationBox);
        }

        var footerRow = Box.New(Orientation.Horizontal, 8);
        footerRow.Valign = Align.Center;

        var votesText = PostFormatting.FormatVotesLine(quiz.TotalVotes, quiz.TotalVotesText);
        if (!string.IsNullOrEmpty(votesText))
        {
            var votesLabel = Label.New(votesText);
            votesLabel.Xalign = 0;
            votesLabel.AddCssClass("caption");
            votesLabel.AddCssClass("dim-label");
            footerRow.Append(votesLabel);
        }

        if (isMutating)
        {
            var spinner = Spinner.New();
            spinner.WidthRequest = 14;
            spinner.HeightRequest = 14;
            spinner.Valign = Align.Center;
            footerRow.Append(spinner);
        }

        if (footerRow.GetFirstChild() is not null)
            container.Append(footerRow);

        return container;
    }

    private enum PollFillKind
    {
        Neutral,
        Selected,
        Correct,
        Wrong
    }

    private static DrawingArea CreatePollFillArea(double fraction, PollFillKind kind)
    {
        var area = DrawingArea.New();
        area.CanTarget = false;
        area.Hexpand = true;
        area.Vexpand = true;
        area.Halign = Align.Fill;
        area.Valign = Align.Fill;

        if (fraction > 0.0)
            area.SetDrawFunc((drawingArea, cr, width, height) =>
                DrawPollFill(drawingArea, cr, width, height, fraction, kind));

        return area;
    }

    private static void DrawPollFill(
        DrawingArea area,
        Cairo.Context cr,
        int width,
        int height,
        double fraction,
        PollFillKind kind)
    {
        if (width <= 0 || height <= 0 || fraction <= 0.0)
            return;

        var fillWidth = Math.Clamp(width * fraction, 0.0, width);
        if (fillWidth <= 0.5)
            return;

        var (colorName, alpha) = kind switch
        {
            PollFillKind.Selected => ("accent_bg_color", 0.24),
            PollFillKind.Correct => ("success_color", 0.24),
            PollFillKind.Wrong => ("error_color", 0.24),
            _ => ("window_fg_color", 0.09)
        };

#pragma warning disable CS0612 // LookupColor is the standard GTK4 CSS variable lookup used in CommentRowView
        if (area.GetStyleContext().LookupColor(colorName, out var color))
            cr.SetSourceRgba(color.Red, color.Green, color.Blue, alpha);
        else
            cr.SetSourceRgba(0.5, 0.5, 0.5, alpha);
#pragma warning restore CS0612

        cr.Rectangle(0, 0, fillWidth, height);
        cr.Fill();
    }

    private Widget BuildEmbeddedVideoWidget(VideoSummary video, CancellationToken ct)
    {
        var card = Box.New(Orientation.Horizontal, 0);
        card.Hexpand = true;
        card.Overflow = Overflow.Hidden;
        card.AddCssClass("post-embedded-card");
        card.TooltipText = VideoCardFormatting.FormatCardTooltip(video);

        var thumbOverlay = Overlay.New();
        thumbOverlay.WidthRequest = EmbeddedThumbWidth;
        thumbOverlay.HeightRequest = EmbeddedThumbHeight;
        thumbOverlay.Overflow = Overflow.Hidden;
        thumbOverlay.AddCssClass("post-embedded-thumb");

        var thumbStack = CreateSmallImageStack(
            video.ThumbnailUrl,
            EmbeddedThumbWidth,
            EmbeddedThumbHeight,
            null,
            ct,
            ContentFit.Cover);
        thumbOverlay.SetChild(thumbStack);

        if (video.Duration > TimeSpan.Zero)
        {
            var durationLabel = Label.New(VideoCardFormatting.FormatDuration(video.Duration));
            durationLabel.Halign = Align.End;
            durationLabel.Valign = Align.End;
            durationLabel.MarginEnd = 6;
            durationLabel.MarginBottom = 6;
            durationLabel.CanTarget = false;
            durationLabel.AddCssClass("duration-pill");
            durationLabel.AddCssClass("caption");
            thumbOverlay.AddOverlay(durationLabel);
        }

        card.Append(thumbOverlay);

        var metaBox = Box.New(Orientation.Vertical, 4);
        metaBox.Hexpand = true;
        metaBox.Valign = Align.Center;
        metaBox.AddCssClass("post-embedded-meta");

        var titleLabel = Label.New(video.Title);
        titleLabel.Xalign = 0;
        titleLabel.Wrap = true;
        titleLabel.WrapMode = WrapMode.WordChar;
        titleLabel.Lines = 2;
        titleLabel.Ellipsize = EllipsizeMode.End;
        titleLabel.AddCssClass("heading");
        metaBox.Append(titleLabel);

        var metaParts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(video.DisplayChannelName))
            metaParts.Add(video.DisplayChannelName);
        if (video.ViewCount is { } views and >= 0)
            metaParts.Add(VideoCardFormatting.FormatViewCount(views));
        if (video.PublishedAt is { } pub)
            metaParts.Add(VideoCardFormatting.FormatUploadAge(pub, DateTimeOffset.Now));

        if (metaParts.Count > 0)
        {
            var subLabel = Label.New(string.Join(" · ", metaParts));
            subLabel.Xalign = 0;
            subLabel.Ellipsize = EllipsizeMode.End;
            subLabel.AddCssClass("caption");
            subLabel.AddCssClass("dim-label");
            metaBox.Append(subLabel);
        }

        card.Append(metaBox);

        var click = GestureClick.New();
        click.Button = 0;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onReleased = (sender, _) =>
        {
            var btn = sender.GetCurrentButton();
            if (btn == 1)
            {
                playback.PlayAsync(new PlaybackRequest([video])).FireAndForget(Logger);
            }
            else if (btn == 2)
            {
                queue.Add(video);
                notifications?.ShowToast($"Added “{video.Title}” to Watch Queue");
            }
        };
        click.OnReleased += onReleased;
        card.AddController(click);
        _attachmentCleanup.Add(() =>
        {
            click.OnReleased -= onReleased;
            card.RemoveController(click);
        });

        return card;
    }

    private Widget BuildEmbeddedPlaylistWidget(PlaylistPostAttachment playlist, CancellationToken ct)
    {
        var card = Box.New(Orientation.Horizontal, 0);
        card.Hexpand = true;
        card.Overflow = Overflow.Hidden;
        card.AddCssClass("post-embedded-card");
        card.TooltipText = "Open playlist in browser";

        var thumbOverlay = Overlay.New();
        thumbOverlay.WidthRequest = EmbeddedThumbWidth;
        thumbOverlay.HeightRequest = EmbeddedThumbHeight;
        thumbOverlay.Overflow = Overflow.Hidden;
        thumbOverlay.AddCssClass("post-embedded-thumb");

        var thumbStack = CreateSmallImageStack(
            playlist.ThumbnailUrl,
            EmbeddedThumbWidth,
            EmbeddedThumbHeight,
            null,
            ct,
            ContentFit.Cover);
        thumbOverlay.SetChild(thumbStack);

        var badgeBox = Box.New(Orientation.Horizontal, 4);
        badgeBox.Halign = Align.End;
        badgeBox.Valign = Align.End;
        badgeBox.MarginEnd = 6;
        badgeBox.MarginBottom = 6;
        badgeBox.CanTarget = false;
        badgeBox.AddCssClass("duration-pill");

        var badgeIcon = Image.NewFromIconName("view-list-symbolic");
        badgeIcon.PixelSize = 12;
        badgeBox.Append(badgeIcon);

        var badgeText = playlist.VideoCount is { } count and > 0
            ? count == 1 ? "1 video" : $"{count} videos"
            : "Playlist";
        var badgeLabel = Label.New(badgeText);
        badgeLabel.AddCssClass("caption");
        badgeBox.Append(badgeLabel);
        thumbOverlay.AddOverlay(badgeBox);

        card.Append(thumbOverlay);

        var metaBox = Box.New(Orientation.Vertical, 4);
        metaBox.Hexpand = true;
        metaBox.Valign = Align.Center;
        metaBox.AddCssClass("post-embedded-meta");

        var titleLabel = Label.New(playlist.Title);
        titleLabel.Xalign = 0;
        titleLabel.Wrap = true;
        titleLabel.WrapMode = WrapMode.WordChar;
        titleLabel.Lines = 2;
        titleLabel.Ellipsize = EllipsizeMode.End;
        titleLabel.AddCssClass("heading");
        metaBox.Append(titleLabel);

        var subtitle = string.IsNullOrWhiteSpace(playlist.AuthorName)
            ? "YouTube Playlist"
            : $"{playlist.AuthorName} · Playlist";
        var subLabel = Label.New(subtitle);
        subLabel.Xalign = 0;
        subLabel.Ellipsize = EllipsizeMode.End;
        subLabel.AddCssClass("caption");
        subLabel.AddCssClass("dim-label");
        metaBox.Append(subLabel);

        card.Append(metaBox);

        AttachClickGesture(card, () => LaunchExternalUrlAsync(playlist.Url).FireAndForget(Logger));
        return card;
    }

    private Widget BuildSharedPostWidget(YouTubePost original, CancellationToken ct)
    {
        var card = Box.New(Orientation.Vertical, 8);
        card.Hexpand = true;
        card.AddCssClass("post-shared-card");

        var header = Box.New(Orientation.Horizontal, 8);
        header.Valign = Align.Center;

        var avatarStack = CreateSmallImageStack(
            original.AuthorAvatarUrl,
            SharedAvatarSize,
            SharedAvatarSize,
            "post-author-avatar",
            ct,
            ContentFit.Cover,
            "avatar-default-symbolic");
        header.Append(avatarStack);

        var authorLabel = Label.New(original.AuthorName);
        authorLabel.Xalign = 0;
        authorLabel.Ellipsize = EllipsizeMode.End;
        authorLabel.AddCssClass("caption-heading");
        header.Append(authorLabel);

        var published = PostFormatting.FormatPublishedLine(original);
        if (!string.IsNullOrWhiteSpace(published))
        {
            var dot = Label.New("·");
            dot.AddCssClass("caption");
            dot.AddCssClass("dim-label");
            header.Append(dot);

            var timeLabel = Label.New(published);
            timeLabel.AddCssClass("caption");
            timeLabel.AddCssClass("dim-label");
            header.Append(timeLabel);
        }

        card.Append(header);

        if (!string.IsNullOrWhiteSpace(original.Text))
        {
            var body = Label.New(original.Text);
            body.Xalign = 0;
            body.Wrap = true;
            body.WrapMode = WrapMode.WordChar;
            body.Lines = 6;
            body.Ellipsize = EllipsizeMode.End;
            card.Append(body);
        }

        switch (original.Attachment)
        {
            case ImagePostAttachment img:
                card.Append(BuildSingleImageWidget(img, ct));
                break;
            case MultiImagePostAttachment multi:
                card.Append(BuildMultiImageGalleryWidget(multi, ct));
                break;
            case VideoPostAttachment vid:
                card.Append(BuildEmbeddedVideoWidget(vid.Video, ct));
                break;
            case PlaylistPostAttachment pl:
                card.Append(BuildEmbeddedPlaylistWidget(pl, ct));
                break;
            case PollPostAttachment poll:
            {
                var summary = Label.New($"Poll · {poll.Choices.Count} options");
                summary.Xalign = 0;
                summary.AddCssClass("caption");
                summary.AddCssClass("dim-label");
                card.Append(summary);
                break;
            }
            case QuizPostAttachment quiz:
            {
                var summary = Label.New($"Quiz · {quiz.Choices.Count} options");
                summary.Xalign = 0;
                summary.AddCssClass("caption");
                summary.AddCssClass("dim-label");
                card.Append(summary);
                break;
            }
        }

        AttachClickGesture(card, () => interactions.OpenPost(original));
        return card;
    }

    private Widget BuildUnknownAttachmentWidget(string postUrl)
    {
        var row = Box.New(Orientation.Horizontal, 10);
        row.Valign = Align.Center;
        row.AddCssClass("post-unknown-attachment");

        var label = Label.New("This post contains an attachment that isn't supported yet.");
        label.Xalign = 0;
        label.Hexpand = true;
        label.Wrap = true;
        label.AddCssClass("caption");
        label.AddCssClass("dim-label");
        row.Append(label);

        var openBtn = Button.NewWithLabel("Open on YouTube");
        openBtn.AddCssClass("flat");
        SignalHandler<Button> onClicked = (_, _) => LaunchExternalUrlAsync(postUrl).FireAndForget(Logger);
        openBtn.OnClicked += onClicked;
        _attachmentCleanup.Add(() => openBtn.OnClicked -= onClicked);
        row.Append(openBtn);

        return row;
    }

    private Stack CreateSmallImageStack(
        string? imageUrl,
        int width,
        int height,
        string? cssClass,
        CancellationToken ct,
        ContentFit fit = ContentFit.Cover,
        string fallbackIconName = "image-missing-symbolic")
    {
        var stack = Stack.New();
        stack.WidthRequest = width;
        stack.HeightRequest = height;
        stack.Overflow = Overflow.Hidden;
        stack.TransitionType = StackTransitionType.Crossfade;
        stack.TransitionDuration = 150;
        if (!string.IsNullOrWhiteSpace(cssClass))
            stack.AddCssClass(cssClass);

        var skeleton = Bin.New();
        skeleton.AddCssClass("media-skeleton");
        if (string.Equals(cssClass, "post-author-avatar", StringComparison.Ordinal))
            skeleton.AddCssClass("media-skeleton-circle");
        stack.AddNamed(skeleton, MediaStackState.Loading);

        var picture = Picture.New();
        picture.ContentFit = fit;
        picture.CanShrink = true;
        picture.WidthRequest = width;
        picture.HeightRequest = height;
        stack.AddNamed(picture, MediaStackState.Picture);

        var fallback = Image.NewFromIconName(fallbackIconName);
        fallback.PixelSize = Math.Min(20, Math.Min(width, height) / 2);
        fallback.Halign = Align.Center;
        fallback.Valign = Align.Center;
        fallback.AddCssClass("media-fallback-icon");
        stack.AddNamed(fallback, MediaStackState.Fallback);

        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            stack.VisibleChildName = MediaStackState.Fallback;
        }
        else
        {
            stack.VisibleChildName = MediaStackState.Loading;
            LoadAttachmentImageAsync(imageUrl, stack, picture, width * 2, height * 2, allowAnimation: false, ct)
                .FireAndForget(Logger);
        }

        return stack;
    }

    private async Task LoadAttachmentImageAsync(
        string url,
        Stack stack,
        Picture picture,
        int decodeWidth,
        int decodeHeight,
        bool allowAnimation,
        CancellationToken ct)
    {
        try
        {
            var cached = await thumbnails.GetThumbnailAsync(url, ct).ConfigureAwait(false);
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

            if (allowAnimation &&
                (PostFormatting.LooksLikeAnimatedImage(url) ||
                 cached.LocalPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)))
            {
                ViewAsync.Post(() =>
                    LoadAnimatedAttachmentAsync(cached.LocalPath, stack, picture, decodeWidth, decodeHeight, ct)
                        .FireAndForget(Logger));
                return;
            }

            using var pixbuf = await ImagePixbufLoader
                .DecodeAsync(cached.LocalPath, decodeWidth, decodeHeight, ct)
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

                _attachmentTextures.Add(texture);
                picture.SetPaintable(texture);
                stack.VisibleChildName = MediaStackState.Picture;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to load post attachment image");
            ViewAsync.Post(() =>
            {
                if (!IsRetired && !ct.IsCancellationRequested)
                    stack.VisibleChildName = MediaStackState.Fallback;
            });
        }
    }

    private async Task LoadAnimatedAttachmentAsync(
        string localPath,
        Stack stack,
        Picture picture,
        int decodeWidth,
        int decodeHeight,
        CancellationToken ct)
    {
        if (IsRetired || ct.IsCancellationRequested)
            return;

        try
        {
            var animation = new AnimatedImage(picture);
            _attachmentAnimations.Add(animation);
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
            Logger.Debug(ex, "Animated post image failed; falling back to static decode");
            using var pixbuf = await ImagePixbufLoader
                .DecodeAsync(localPath, decodeWidth, decodeHeight, ct)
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

                _attachmentTextures.Add(texture);
                picture.SetPaintable(texture);
                stack.VisibleChildName = MediaStackState.Picture;
            });
        }
    }

    private void AttachClickGesture(Widget widget, Action onClick)
    {
        var click = GestureClick.New();
        click.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> handler = (_, _) => onClick();
        click.OnReleased += handler;
        widget.AddController(click);
        _attachmentCleanup.Add(() =>
        {
            click.OnReleased -= handler;
            widget.RemoveController(click);
        });
    }

    private void OpenLightbox(IReadOnlyList<YouTubePostImage> images, int initialIndex)
    {
        if (IsRetired || images.Count == 0)
            return;

        Root.PresentDialog<PostImageDialog>(Context, dialog => dialog.BindImages(images, initialIndex));
    }

    private static int EstimateDisplayHeight(YouTubePostImage image)
    {
        if (image.Width <= 0 || image.Height <= 0)
            return 340;

        var scaled = (int)Math.Round(660.0 * image.Height / image.Width);
        return Math.Clamp(scaled, MinSingleImageHeight, MaxSingleImageHeight);
    }

    private void OnAuthorClicked()
    {
        if (IsRetired || !TryGetViewModel(out var state))
            return;

        PostMorePopover.Popdown();
        if (!state.Post.HasNavigableAuthor || state.IsOnAuthorChannel)
            return;

        navigation.NavigateToChannel(state.Post.AuthorUrl!, state.Post.AuthorName);
    }

    private void OnCopyLinkClicked()
    {
        if (IsRetired || !TryGetViewModel(out var state))
            return;

        PostMorePopover.Popdown();
        if (string.IsNullOrWhiteSpace(state.Post.Url))
            return;

        Clipboard.SetText(state.Post.Url);
        notifications?.ShowToast("Post link copied");
    }

    private async Task OnOpenInBrowserClicked(CancellationToken ct)
    {
        if (IsRetired || !TryGetViewModel(out var state))
            return;

        PostMorePopover.Popdown();
        await LaunchExternalUrlAsync(state.Post.Url, ct);
    }

    private void OnReadMoreClicked()
    {
        if (IsRetired || !TryGetViewModel(out var state))
            return;

        _isBodyExpanded = !_isBodyExpanded;
        ApplyBody(state);
    }

    private void OnLikeClicked()
    {
        if (IsRetired || !TryGetViewModel(out var state))
            return;

        interactions.ToggleLikeAsync(state.Post.Id).FireAndForget(Logger);
    }

    private void OnDislikeClicked()
    {
        if (IsRetired || !TryGetViewModel(out var state))
            return;

        interactions.ToggleDislikeAsync(state.Post.Id).FireAndForget(Logger);
    }

    private void OnCommentsClicked()
    {
        if (IsRetired || !TryGetViewModel(out var state))
            return;

        interactions.OpenComments(state.Post);
    }

    private bool OnBodyActivateLink(Label sender, Label.ActivateLinkSignalArgs args)
    {
        var uri = args.Uri;
        if (string.IsNullOrWhiteSpace(uri))
            return true;

        if (uri.StartsWith(RichLabelMarkup.HashtagScheme, StringComparison.Ordinal))
        {
            var tag = uri[RichLabelMarkup.HashtagScheme.Length..];
            if (!string.IsNullOrWhiteSpace(tag))
                navigation.NavigateToSearch(tag);
            return true;
        }

        var parsed = YouTubeUrlParser.Parse(uri);
        switch (parsed)
        {
            case YouTubeUrlParseResult.Video(var videoId):
                playback.PlayAsync(new PlaybackRequest([VideoSummary.CreatePlaceholder(videoId, false, parsed.CanonicalWatchUrl)]))
                    .FireAndForget(Logger);
                return true;
            case YouTubeUrlParseResult.Shorts(var videoId):
                playback.PlayAsync(new PlaybackRequest([VideoSummary.CreatePlaceholder(videoId, true, parsed.CanonicalWatchUrl)]))
                    .FireAndForget(Logger);
                return true;
            case YouTubeUrlParseResult.Channel(var channelPath):
                navigation.NavigateToChannel($"https://www.youtube.com/{channelPath.Trim('/')}");
                return true;
            case YouTubeUrlParseResult.Post(var postId):
                navigation.NavigateToPost(postId);
                return true;
            default:
                LaunchExternalUrlAsync(uri).FireAndForget(Logger);
                return true;
        }
    }

    private async Task LaunchExternalUrlAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            Clipboard.SetText(url);
            notifications?.ShowToast("Link copied");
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
            Logger.Warning(ex, "Failed to open external URL from post");
            Clipboard.SetText(url);
            notifications?.ShowToast("Link copied");
        }
    }

    private void CancelAndReleaseAvatar()
    {
        _avatarCts?.Cancel();
        _avatarCts?.Dispose();
        _avatarCts = null;

        PostAvatarPicture.SetPaintable(null);
        _avatarTexture?.Dispose();
        _avatarTexture = null;
    }

    private void ClearAttachmentWidgets()
    {
        _boundAttachmentSignature = null;

        _attachmentCts?.Cancel();
        _attachmentCts?.Dispose();
        _attachmentCts = null;

        foreach (var cleanup in _attachmentCleanup)
            cleanup();
        _attachmentCleanup.Clear();

        foreach (var animation in _attachmentAnimations)
            animation.Dispose();
        _attachmentAnimations.Clear();

        while (PostAttachmentContainer.GetFirstChild() is { } child)
            PostAttachmentContainer.Remove(child);

        foreach (var texture in _attachmentTextures)
            texture.Dispose();
        _attachmentTextures.Clear();
    }
}
