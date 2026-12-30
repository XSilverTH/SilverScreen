using Adw;
using Cairo;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Account.Profile;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Player.RichText;
using AnimatedImage = Giral.Controls.AnimatedImage;
using Constants = Pango.Constants;

namespace SilverScreen.Player.Comments;

[View]
public sealed partial class CommentRowView(
    CommentsViewModel viewModel,
    CommentsRowContext rowContext,
    PlayerLinkRouter linkRouter,
    IThumbnailService? thumbnails = null,
    AccountViewModel? account = null)
    : View<Box, CommentRowState>
{
    private const int AvatarSize = 32;
    private const int TopLevelAvatarSize = 28;
    private const int ReplyAvatarSize = 22;
    private const int MaxGifWidth = 240;
    private const int MaxGifHeight = 160;
    private const int RailLeadingMargin = 4;
    private const int RailWidth = 12;
    private const int MaxVisualDepth = 3;
    private const double CollapsedVisibleLines = 5.75;
    private const double LongCommentThresholdLines = 6.5;
    private const uint ExpandAnimationDurationMs = 220;
    private const uint RowTransitionDurationMs = 180;
    private static readonly ILogger Logger = Log.ForContext<CommentRowView>();

    private CancellationTokenSource? _avatarCts;
    private bool _avatarLoaded;
    private Texture? _avatarTexture;
    private EquatableArray<string> _boundAncestorCommentIds;
    private string? _boundAvatarUrl;
    private int _boundDepth;
    private string? _boundGifUrl;
    private bool _boundIsCollapsing;
    private bool _boundIsEditing;
    private bool _boundIsFirstSibling = true;
    private bool _boundIsLastInThread = true;
    private bool _boundIsPostingReply;
    private bool _boundIsReplying;
    private bool _boundIsTextExpanded;
    private string? _boundLoadMoreRepliesParentId;
    private string? _boundText;
    private string? _boundThreadRootCommentId;
    private AnimatedImage? _commentGif;
    private DeleteConfirmControls? _deleteConfirmControls;
    private CommentComposerWidget? _editComposer;
    private DoubleAnimator _expandAnimator = null!;
    private int _fullTextHeight;
    private GifControls? _gifControls;
    private bool _gifLoaded;
    private bool _isHovered;
    private bool _isLongComment;
    private string? _lastBoundCommentId;
    private string? _localHoveredRailTargetId;
    private MoreMenuControls? _moreMenuControls;
    private bool _pendingEnterReveal;
    private bool _pendingOverlaySync;
    private string? _pendingResetCommentId;
    private CommentComposerWidget? _replyComposer;
    private bool _resetScheduled;

    internal string? BoundCommentId => TryGetViewModel(out var state) ? state.Comment.Id : null;
    internal bool IsLongAndExpanded => _isLongComment && _boundIsTextExpanded && !_boundIsEditing;

    protected override void OnInitialized()
    {
        rowContext.RegisterRow(this);
        _expandAnimator = new DoubleAnimator(CommentTextClip);

        CommentTreeGutter.SetDrawFunc(DrawTreeLines);
        CommentTreeGutter.SetCursorFromName("pointer");
        DisableInnerScrollCapture(CommentTextClip);

        if (CommentTextClip.Vadjustment is { } textVadj)
        {
            SignalHandler<Adjustment> onChanged = OnTextClipAdjustmentChanged;
            textVadj.OnChanged += onChanged;
            Lifetime.OnRetire(() => textVadj.OnChanged -= onChanged);
        }

        var railMotion = EventControllerMotion.New();
        SignalHandler<EventControllerMotion, EventControllerMotion.EnterSignalArgs> onRailEnter = (_, args) =>
            UpdateHoveredRail(args.X);
        SignalHandler<EventControllerMotion, EventControllerMotion.MotionSignalArgs> onRailMotion = (_, args) =>
            UpdateHoveredRail(args.X);
        SignalHandler<EventControllerMotion> onRailLeave = (_, _) => ClearHoveredRail();
        railMotion.OnEnter += onRailEnter;
        railMotion.OnMotion += onRailMotion;
        railMotion.OnLeave += onRailLeave;
        CommentTreeGutter.AddController(railMotion);

        var railClick = GestureClick.New();
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onRailClick = (_, args) =>
            OnRailClicked(args.X);
        railClick.OnReleased += onRailClick;
        CommentTreeGutter.AddController(railClick);

        var cardMotion = EventControllerMotion.New();
        cardMotion.SetPropagationPhase(PropagationPhase.Capture);
        SignalHandler<EventControllerMotion, EventControllerMotion.EnterSignalArgs> onEnter = (_, _) =>
            SetCardHovered(true);
        SignalHandler<EventControllerMotion> onLeave = (_, _) => SetCardHovered(false);
        cardMotion.OnEnter += onEnter;
        cardMotion.OnLeave += onLeave;
        CommentCard.AddController(cardMotion);

        Lifetime.OnRetire(() =>
        {
            ClearHoveredRail();
            rowContext.UnregisterRow(this);
            FlushUnbindReset();
            _expandAnimator.Stop();
            _editComposer?.Dispose();
            _replyComposer?.Dispose();
            railMotion.OnEnter -= onRailEnter;
            railMotion.OnMotion -= onRailMotion;
            railMotion.OnLeave -= onRailLeave;
            CommentTreeGutter.RemoveController(railMotion);
            railClick.OnReleased -= onRailClick;
            CommentTreeGutter.RemoveController(railClick);
            cardMotion.OnEnter -= onEnter;
            cardMotion.OnLeave -= onLeave;
            CommentCard.RemoveController(cardMotion);
        });
    }

    protected override void OnViewModelBound()
    {
        var rowState = ViewModel;
        var sameCommentRebind = _pendingResetCommentId is not null &&
                                string.Equals(_pendingResetCommentId, rowState.Comment.Id, StringComparison.Ordinal);

        if (sameCommentRebind)
            _pendingResetCommentId = null;
        else if (_pendingResetCommentId is not null)
            FlushUnbindReset();

        var gifUrl = rowState.Comment.GifUrl;
        var preserveGif = sameCommentRebind && _commentGif is not null && _gifLoaded &&
                          !string.IsNullOrEmpty(gifUrl) &&
                          string.Equals(_boundGifUrl, gifUrl, StringComparison.Ordinal);

        if (!preserveGif && (_commentGif is not null || gifUrl is null))
            DisposeGifNow();

        ApplyRowState(rowState);

        Bindings.Observe(rowContext, static ctx => ctx.ComposerAvatarTexture, texture =>
        {
            if (_boundIsReplying)
                _replyComposer?.SetAvatarTexture(texture);
        });

        Bindings.Observe(rowContext, static ctx => ctx.HoveredCollapseTargetId, _ =>
        {
            if (_boundDepth > 0)
                CommentTreeGutter.QueueDraw();
        });

        if (account is not null)
            Bindings.Observe(account, static a => a.HasManualSession, _ =>
            {
                if (TryGetViewModel(out var current))
                    CommentReplyButton.SetVisible(current.CanReply && account.HasManualSession);
            });

        BindingLifetime.OnRetire(ScheduleUnbindReset);
        if (!preserveGif && gifUrl is not null)
            BindCommentGif(gifUrl);
    }

    private void ApplyRowState(CommentRowState rowState)
    {
        var comment = rowState.Comment;
        var displayText = rowState.IsTranslated && !string.IsNullOrEmpty(rowState.TranslatedText)
            ? rowState.TranslatedText
            : comment.Text;
        var sameId = string.Equals(_lastBoundCommentId, comment.Id, StringComparison.Ordinal);
        var sameText = string.Equals(_boundText, displayText, StringComparison.Ordinal);
        _lastBoundCommentId = comment.Id;

        CommentAuthorLabel.SetText(comment.AuthorName);
        CommentPublishedTimeLabel.SetText(comment.PublishedTimeText);
        CommentPublishedTimeLabel.SetVisible(!string.IsNullOrWhiteSpace(comment.PublishedTimeText));

        UpdateCommentAvatar(comment.AuthorAvatarUrl);
        UpdateLikeButton(comment);
        UpdateManagementControls(comment, sameId, rowState);

        _boundDepth = Math.Max(0, rowState.Depth);
        _boundIsFirstSibling = rowState.IsFirstSibling;
        _boundIsLastInThread = rowState.IsLastInThread;
        _boundThreadRootCommentId = rowState.ThreadRootCommentId;
        _boundAncestorCommentIds = rowState.AncestorCommentIds;

        var isTopLevel = _boundDepth == 0;
        var avatarSize = isTopLevel ? TopLevelAvatarSize : ReplyAvatarSize;
        CommentAvatarStack.SetSizeRequest(avatarSize, avatarSize);
        CommentAvatarPicture.SetSize(avatarSize);

        var showReplyTo = _boundDepth > MaxVisualDepth && !string.IsNullOrWhiteSpace(rowState.ReplyToAuthorName);
        CommentReplyToLabel.SetVisible(showReplyTo);
        CommentReplyToLabel.SetText(showReplyTo ? $"↳ {rowState.ReplyToAuthorName}" : string.Empty);

        var effectiveDepth = Math.Min(_boundDepth, MaxVisualDepth);
        CommentTreeGutter.SetVisible(effectiveDepth > 0);
        CommentContentBox.SetMarginStart(effectiveDepth > 0 ? 6 : 12);
        CommentContentBox.SetMarginTop(effectiveDepth > 0 ? 8 : 12);
        CommentContentBox.SetMarginBottom(effectiveDepth > 0 ? 8 : 12);
        if (effectiveDepth > 0)
        {
            CommentTreeGutter.SetContentWidth(RailLeadingMargin + effectiveDepth * RailWidth);
            CommentTreeGutter.QueueDraw();
        }

        CommentCard.SetCssClass("comment-row-top", isTopLevel && !rowState.IsLastInThread);
        CommentCard.SetCssClass("comment-row-middle", !isTopLevel && !rowState.IsLastInThread);
        CommentCard.SetCssClass("comment-row-bottom", !isTopLevel && rowState.IsLastInThread);

        if (!sameId || !sameText)
        {
            _boundText = displayText;
            SetCommentText(displayText, rowContext.GetOrBuildMarkup(comment.Id, displayText));
        }

        CommentBodyOverlay.SetVisible(!rowState.IsEditing &&
                                      (comment.GifUrl is null || !string.IsNullOrWhiteSpace(displayText)));
        UpdateTextExpansionState(sameId, rowState.IsTextExpanded);

        CommentTranslateButton.SetVisible(rowState.CanTranslate);
        CommentTranslateButton.SetSensitive(!rowState.IsTranslating);
        CommentTranslateStack.VisibleChildName = rowState.IsTranslating ? "loading" : "idle";
        CommentTranslateButton.SetCssClass("accent", rowState.IsTranslated);
        CommentTranslateButton.SetTooltipText(rowState.IsTranslating
            ? "Translating…"
            : !string.IsNullOrWhiteSpace(rowState.TranslationError)
                ? rowState.TranslationError
                : rowState.IsTranslated
                    ? "Show original"
                    : "Translate comment");

        // Unified footer button: top-level "Show N replies" OR expanded thread's "Load more replies" (mutually exclusive).
        _boundLoadMoreRepliesParentId = rowState.LoadMoreRepliesParentId;
        var showLoadMore = !string.IsNullOrEmpty(rowState.LoadMoreRepliesParentId);
        var showTopReplies = isTopLevel && (rowState.ReplyCount > 0 || rowState.HasMoreReplies) &&
                             rowState.IsLastInThread;
        CommentFooterButton.SetVisible(showLoadMore || showTopReplies);
        if (showLoadMore)
        {
            CommentFooterButton.SetSensitive(!rowState.IsLoadingMoreReplies);
            CommentFooterIconStack.VisibleChildName = rowState.IsLoadingMoreReplies ? "loading" : "idle";
            CommentFooterLabel.SetText(rowState.LoadMoreRepliesRemainingCount > 0
                ? $"Load more replies ({rowState.LoadMoreRepliesRemainingCount:N0} remaining)"
                : "Load more replies");
        }
        else if (showTopReplies)
        {
            CommentFooterButton.SetSensitive(!rowState.IsLoadingReplies);
            CommentFooterIconStack.VisibleChildName = rowState.IsLoadingReplies ? "loading" : "idle";
            CommentFooterLabel.SetText(rowState.ReplyCount > 0
                ? $"Show {FormatReplyCount(rowState.ReplyCount)}"
                : "Show replies");
        }

        CommentThreadDivider.SetVisible(isTopLevel && !rowState.IsLastInThread);

        var showNestedToggle = !isTopLevel && (rowState.ReplyCount > 0 || rowState.HasMoreReplies) &&
                               (!rowState.RepliesExpanded || rowState.IsLoadingReplies);
        CommentNestedRepliesButton.SetVisible(showNestedToggle);
        if (showNestedToggle)
        {
            CommentNestedRepliesButton.SetSensitive(!rowState.IsLoadingReplies);
            CommentNestedRepliesIconStack.VisibleChildName = rowState.IsLoadingReplies ? "loading" : "idle";
            CommentNestedRepliesLabel.SetText(rowState.ReplyCount > 0
                ? $"Show {FormatReplyCount(rowState.ReplyCount)}"
                : "Show replies");
        }

        ApplyRowRevealState(comment.Id, sameId, rowState.IsCollapsing);
        UpdateReplyControls(sameId, rowState);
    }

    private void ApplyRowRevealState(string commentId, bool sameId, bool isCollapsing)
    {
        _boundIsCollapsing = isCollapsing;
        if (isCollapsing)
        {
            _pendingEnterReveal = false;
            CommentRowRevealer.SetTransitionDuration(RowTransitionDurationMs);
            CommentRowRevealer.SetRevealChild(false);
        }
        else if (!sameId && rowContext.ConsumePendingEnter(commentId))
        {
            _pendingEnterReveal = true;
            CommentRowRevealer.SetTransitionDuration(0);
            CommentRowRevealer.SetRevealChild(false);
            ViewAsync.Idle(() =>
            {
                if (IsRetired || !_pendingEnterReveal || _boundIsCollapsing ||
                    !string.Equals(BoundCommentId, commentId, StringComparison.Ordinal))
                    return;

                _pendingEnterReveal = false;
                CommentRowRevealer.SetTransitionDuration(RowTransitionDurationMs);
                CommentRowRevealer.SetRevealChild(true);
            });
        }
        else if (!_pendingEnterReveal)
        {
            CommentRowRevealer.SetTransitionDuration(0);
            CommentRowRevealer.SetRevealChild(true);
            CommentRowRevealer.SetTransitionDuration(RowTransitionDurationMs);
        }
    }

    private void ScheduleUnbindReset()
    {
        if (IsRetired || !Lifetime.IsActive)
        {
            FlushUnbindReset();
            return;
        }

        _pendingResetCommentId = _lastBoundCommentId ?? string.Empty;
        if (_resetScheduled)
            return;

        _resetScheduled = true;
        try
        {
            ViewAsync.Idle(() =>
            {
                _resetScheduled = false;
                if (!IsRetired && _pendingResetCommentId is not null)
                    FlushUnbindReset();
            });
        }
        catch (ObjectDisposedException)
        {
            _resetScheduled = false;
            FlushUnbindReset();
        }
    }

    private void FlushUnbindReset()
    {
        _pendingResetCommentId = null;
        DisposeGifNow();
        ClearCommentAvatar();
        ClearHoveredRail();
        _expandAnimator.SetImmediate(0.0);

        _lastBoundCommentId = null;
        _boundText = null;
        _boundLoadMoreRepliesParentId = null;
        _boundThreadRootCommentId = null;
        _boundAncestorCommentIds = default;
        _boundDepth = 0;
        _boundIsCollapsing = false;
        _pendingEnterReveal = false;
        _boundIsEditing = false;
        _boundIsPostingReply = false;
        _boundIsReplying = false;
        _boundIsTextExpanded = false;
        _isHovered = false;
        _isLongComment = false;
        _fullTextHeight = 0;

        CommentRowRevealer.SetTransitionDuration(0);
        CommentRowRevealer.SetRevealChild(true);
        CommentRowRevealer.SetTransitionDuration(RowTransitionDurationMs);
        CommentTextClip.SetPolicy(PolicyType.Never, PolicyType.Never);
        CommentTextClip.SetMaxContentHeight(-1);
        CommentTextClip.SetMinContentHeight(-1);
        CommentTextFade.SetVisible(false);
        CommentExpandRevealer.SetRevealChild(false);
        CommentExpandRevealer.RemoveCssClass("revealed");
        CommentExpandRevealer.SetCanTarget(false);
        CommentDeleteConfirmSlot.SetVisible(false);
        CommentReplyRevealer.SetRevealChild(false);
        _editComposer?.Reset();
        if (_replyComposer is not null)
        {
            _replyComposer.SetAvatarTexture(null);
            _replyComposer.Reset();
        }
    }

    private void DisposeGifNow()
    {
        _boundGifUrl = null;
        _gifLoaded = false;
        _commentGif?.Dispose();
        _commentGif = null;
        CommentGifSlot.SetVisible(false);
        if (_gifControls is { } gif)
        {
            gif.Sizer.SetSizeRequest(-1, -1);
            gif.Picture.SetPaintable(null);
            gif.Stack.VisibleChildName = MediaStackState.Loading;
        }
    }

    private void ClearCommentAvatar()
    {
        _avatarCts?.Cancel();
        _avatarCts?.Dispose();
        _avatarCts = null;
        _boundAvatarUrl = null;
        _avatarLoaded = false;
        var previous = _avatarTexture;
        _avatarTexture = null;
        CommentAvatarPicture.CustomImage = null!;
        previous?.Dispose();
        CommentAvatarStack.VisibleChildName = MediaStackState.Loading;
    }

    private void UpdateCommentAvatar(string? avatarUrl)
    {
        if (string.IsNullOrWhiteSpace(avatarUrl) || thumbnails is null)
        {
            ClearCommentAvatar();
            CommentAvatarStack.VisibleChildName = MediaStackState.Fallback;
            return;
        }

        if (string.Equals(_boundAvatarUrl, avatarUrl, StringComparison.Ordinal) &&
            (_avatarLoaded || _avatarCts is not null))
            return;

        ClearCommentAvatar();
        _boundAvatarUrl = avatarUrl;
        var cts = new CancellationTokenSource();
        _avatarCts = cts;
        LoadAvatarIntoSlotAsync(avatarUrl, cts).FireAndForget(Logger);
    }

    private async Task LoadAvatarIntoSlotAsync(string avatarUrl, CancellationTokenSource cts)
    {
        Texture? texture = null;
        try
        {
            texture = await ImagePixbufLoader
                .LoadTextureAsync(thumbnails!, avatarUrl, AvatarSize, AvatarSize, cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed comment avatar load");
        }

        if (IsRetired || !ReferenceEquals(_avatarCts, cts))
        {
            texture?.Dispose();
            return;
        }

        _avatarCts = null;
        cts.Dispose();

        if (texture is null)
        {
            CommentAvatarStack.VisibleChildName = MediaStackState.Fallback;
            return;
        }

        var previous = _avatarTexture;
        _avatarTexture = texture;
        _avatarLoaded = true;
        CommentAvatarPicture.CustomImage = texture;
        previous?.Dispose();
        CommentAvatarStack.VisibleChildName = MediaStackState.Picture;
    }

    private void BindCommentGif(string url)
    {
        var gifControls = EnsureGifControls();
        _boundGifUrl = url;
        _gifLoaded = false;
        gifControls.Stack.VisibleChildName = MediaStackState.Loading;
        CommentGifSlot.SetVisible(true);
        if (thumbnails is null)
        {
            gifControls.Stack.VisibleChildName = MediaStackState.Fallback;
            return;
        }

        Async.Run(async ct =>
        {
            try
            {
                var image = await thumbnails.GetThumbnailAsync(url, ct);
                ct.ThrowIfCancellationRequested();
                if (image is null)
                {
                    gifControls.Stack.VisibleChildName = MediaStackState.Fallback;
                    return;
                }

                var animation = new AnimatedImage(gifControls.Picture);
                _commentGif = animation;
                animation.PlaybackFailed += (_, ex) =>
                {
                    Logger.Debug(ex, "Failed to display comment GIF");
                    gifControls.Stack.VisibleChildName = MediaStackState.Fallback;
                };
                await animation.LoadAsync(image.LocalPath, ct);
                ct.ThrowIfCancellationRequested();
                _gifLoaded = true;
                ApplyGifDisplaySize(gifControls, gifControls.Picture.Paintable);
                gifControls.Stack.VisibleChildName = MediaStackState.Picture;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Logger.Debug(ex, "Failed to display comment GIF");
                gifControls.Stack.VisibleChildName = MediaStackState.Fallback;
            }
        });
    }

    private bool OnCommentTextActivateLink(Label.ActivateLinkSignalArgs args)
    {
        return linkRouter.Activate(args.Uri);
    }

    private void OnFooterButtonClicked()
    {
        if (_boundLoadMoreRepliesParentId is { } parentId)
        {
            viewModel.LoadMoreRepliesAsync(parentId).FireAndForget(Logger);
            return;
        }

        var targetId = _boundDepth == 0 ? BoundCommentId : _boundThreadRootCommentId;
        if (targetId is not null)
            viewModel.ToggleReplies(targetId);
    }

    private void OnNestedRepliesButtonClicked()
    {
        if (BoundCommentId is { } commentId)
            viewModel.ToggleReplies(commentId);
    }

    private void OnTranslateButtonClicked()
    {
        if (BoundCommentId is { } commentId)
            viewModel.ToggleTranslationAsync(commentId).FireAndForget(Logger);
    }

    private void OnLikeButtonClicked()
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.ToggleLikeAsync(BoundCommentId).FireAndForget(Logger);
    }

    private void OnExpandCollapseButtonClicked()
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.ToggleCommentTextExpanded(BoundCommentId);
    }

    private void UpdateManagementControls(YouTubeComment comment, bool sameId, CommentRowState rowState)
    {
        var showMore = rowState.CanEdit || rowState.CanDelete;
        CommentMoreSlot.SetVisible(showMore);
        if (showMore)
        {
            var moreMenu = EnsureMoreMenu();
            moreMenu.EditButton.SetVisible(rowState.CanEdit);
            moreMenu.DeleteButton.SetVisible(rowState.CanDelete);
            moreMenu.MoreButton.SetSensitive(!rowState.IsEditing && !rowState.IsDeleting);
        }

        if (!sameId)
            CommentDeleteConfirmSlot.SetVisible(false);

        if (rowState.IsDeleting)
        {
            var deleteControls = EnsureDeleteConfirmControls();
            CommentDeleteConfirmSlot.SetVisible(true);
            deleteControls.ConfirmStack.VisibleChildName = "loading";
            deleteControls.ConfirmButton.SetSensitive(false);
            deleteControls.CancelButton.SetSensitive(false);
        }
        else if (_deleteConfirmControls is { } deleteControls)
        {
            deleteControls.ConfirmStack.VisibleChildName = "idle";
            deleteControls.ConfirmButton.SetSensitive(true);
            deleteControls.CancelButton.SetSensitive(true);
        }

        var hasDeleteError = !string.IsNullOrWhiteSpace(rowState.DeleteError);
        CommentActionErrorLabel.SetVisible(hasDeleteError);
        CommentActionErrorLabel.SetText(rowState.DeleteError ?? string.Empty);

        var wasEditing = _boundIsEditing;
        _boundIsEditing = rowState.IsEditing;
        CommentEditSlot.SetVisible(rowState.IsEditing);
        if (rowState.IsEditing)
        {
            UpdatePillVisibility();
            var composer = EnsureEditComposer();
            if (!sameId || !wasEditing)
            {
                composer.SetText(comment.Text);
                composer.Focus();
            }

            composer.SetState(rowState.IsSavingEdit, rowState.EditError);
        }
        else
        {
            _editComposer?.SetError(null);
        }
    }

    private void UpdateReplyControls(bool sameId, CommentRowState rowState)
    {
        var canReply = rowState.CanReply && (account?.HasManualSession ?? true);
        CommentReplyButton.SetVisible(canReply);
        CommentReplyButton.SetSensitive(!rowState.IsPostingReply);
        CommentReplyButton.SetCssClass("accent", rowState.IsReplying);

        var wasReplying = _boundIsReplying;
        _boundIsReplying = rowState.IsReplying;
        _boundIsPostingReply = rowState.IsPostingReply;

        if (!rowState.IsReplying)
        {
            CommentReplyRevealer.SetRevealChild(false);
            _replyComposer?.SetError(null);
            return;
        }

        var composer = EnsureReplyComposer();
        CommentReplyRevealer.SetRevealChild(true);
        composer.SetAvatarTexture(rowContext.ComposerAvatarTexture);

        if (!sameId || !wasReplying)
        {
            composer.SetText(rowState.ReplyDraft ?? string.Empty, true);
            composer.Focus();
        }

        composer.SetState(rowState.IsPostingReply, rowState.ReplyError);
    }

    private void OnReplyButtonClicked()
    {
        if (string.IsNullOrEmpty(BoundCommentId) || _boundIsPostingReply)
            return;

        if (_boundIsReplying)
            viewModel.CancelReply(BoundCommentId);
        else
            viewModel.BeginReply(BoundCommentId);
    }

    private void UpdateLikeButton(YouTubeComment comment)
    {
        CommentHeaderLikesLabel.SetText(PresentationFormatting.FormatCount(comment.LikeCount));
        CommentLikeButton.SetSensitive(comment.CanLike);
        CommentLikeButton.SetTooltipText(comment.IsLiked ? "Unlike comment" : "Like comment");
        CommentLikeIcon.SetFromResource(comment.IsLiked
            ? "/giral/SilverScreen/Assets/liked-symbolic.svg"
            : "/giral/SilverScreen/Assets/like-symbolic.svg");
        CommentLikeButton.SetCssClass("accent", comment.IsLiked);
    }

    private static void ApplyGifDisplaySize(GifControls gifControls, Paintable? paintable)
    {
        var w = paintable?.GetIntrinsicWidth() ?? 0;
        var h = paintable?.GetIntrinsicHeight() ?? 0;
        if (w <= 0 || h <= 0)
        {
            gifControls.Sizer.SetSizeRequest(180, 120);
            return;
        }

        var scale = Math.Min(1.0, Math.Min((double)MaxGifWidth / w, (double)MaxGifHeight / h));
        gifControls.Sizer.SetSizeRequest(Math.Max(1, (int)Math.Round(w * scale)),
            Math.Max(1, (int)Math.Round(h * scale)));
    }

    private string? ResolveRailTargetId(int visualColumn)
    {
        if (_boundAncestorCommentIds.Count == 0 || visualColumn < 0)
            return null;
        if (_boundAncestorCommentIds.Count <= MaxVisualDepth)
            return visualColumn < _boundAncestorCommentIds.Count ? _boundAncestorCommentIds[visualColumn] : null;
        return visualColumn >= MaxVisualDepth - 1
            ? _boundAncestorCommentIds[^1]
            : _boundAncestorCommentIds[visualColumn];
    }

    private string? ResolveRailTargetIdAtX(double x)
    {
        var effectiveDepth = Math.Min(_boundDepth, MaxVisualDepth);
        if (effectiveDepth <= 0)
            return null;
        var col = Math.Clamp((int)Math.Floor((x - RailLeadingMargin) / RailWidth), 0, effectiveDepth - 1);
        return ResolveRailTargetId(col);
    }

    private void UpdateHoveredRail(double x)
    {
        if (IsRetired)
            return;

        var targetId = ResolveRailTargetIdAtX(x);
        if (string.Equals(_localHoveredRailTargetId, targetId, StringComparison.Ordinal))
            return;

        _localHoveredRailTargetId = targetId;
        rowContext.HoveredCollapseTargetId = targetId;
    }

    private void ClearHoveredRail()
    {
        var previous = _localHoveredRailTargetId;
        _localHoveredRailTargetId = null;
        if (previous is not null &&
            string.Equals(rowContext.HoveredCollapseTargetId, previous, StringComparison.Ordinal))
            rowContext.HoveredCollapseTargetId = null;
    }

    private void OnRailClicked(double x)
    {
        if (IsRetired || ResolveRailTargetIdAtX(x) is not { Length: > 0 } targetId)
            return;

        ClearHoveredRail();
        rowContext.HoveredCollapseTargetId = null;
        viewModel.BeginCollapseReplies(targetId);
    }

    private void DrawTreeLines(DrawingArea area, Context cr, int width, int height)
    {
        var effectiveDepth = Math.Min(_boundDepth, MaxVisualDepth);
        if (width <= 0 || height <= 0 || effectiveDepth <= 0)
            return;

        var styleContext = area.GetStyleContext();
        var hasFg = styleContext.LookupColor("window_fg_color", out var fg);
        var hasAccent = styleContext.LookupColor("accent_color", out var accent);
        var hoveredTargetId = rowContext.HoveredCollapseTargetId;
        cr.LineCap = LineCap.Round;

        for (var col = 0; col < effectiveDepth; col++)
        {
            var isHovered = !string.IsNullOrEmpty(hoveredTargetId) &&
                            string.Equals(hoveredTargetId, ResolveRailTargetId(col), StringComparison.Ordinal);

            if (isHovered)
            {
                if (hasAccent) cr.SetSourceRgba(accent.Red, accent.Green, accent.Blue, 0.85);
                else if (hasFg) cr.SetSourceRgba(fg.Red, fg.Green, fg.Blue, 0.55);
                else cr.SetSourceRgba(0.3, 0.6, 1.0, 0.85);
                cr.LineWidth = 2.5;
            }
            else
            {
                if (hasFg) cr.SetSourceRgba(fg.Red, fg.Green, fg.Blue, 0.16);
                else cr.SetSourceRgba(0.5, 0.5, 0.5, 0.25);
                cr.LineWidth = 2.0;
            }

            var x = RailLeadingMargin + col * RailWidth + RailWidth / 2.0;
            var yStart = col == 0 && _boundDepth == 1 && _boundIsFirstSibling ? 4.0 : 0.0;
            var yEnd = _boundIsLastInThread ? Math.Max(yStart, height - 6.0) : height;
            cr.MoveTo(x, yStart);
            cr.LineTo(x, yEnd);
            cr.Stroke();
        }
    }

    private void SetCardHovered(bool hovered)
    {
        if (IsRetired || _isHovered == hovered)
            return;
        _isHovered = hovered;
        UpdatePillVisibility();
    }

    private static void DisableInnerScrollCapture(ScrolledWindow scrolledWindow)
    {
        var controllers = scrolledWindow.ObserveControllers();
        for (uint i = 0, count = controllers.GetNItems(); i < count; i++)
            if (controllers.GetObject(i) is EventControllerScroll scrollController)
                scrollController.SetPropagationPhase(PropagationPhase.None);
    }

    private void OnTextClipAdjustmentChanged(Adjustment sender, EventArgs args)
    {
        if (IsRetired)
            return;
        if (sender.Value != 0)
            sender.SetValue(0);

        var nextFullHeight = (int)Math.Ceiling(sender.Upper);
        if (nextFullHeight == _fullTextHeight) return;
        _fullTextHeight = nextFullHeight;
        ApplyClipHeight();
    }

    private void ApplyClipHeight()
    {
        var lineHeight = GetLineHeight();
        var collapsedHeight = (int)Math.Round(lineHeight * CollapsedVisibleLines);
        var thresholdHeight = (int)Math.Round(lineHeight * LongCommentThresholdLines);
        var isLong = !_boundIsEditing && _fullTextHeight > thresholdHeight;

        if (isLong != _isLongComment)
        {
            _isLongComment = isLong;
            ScheduleOverlaySync();
        }

        if (!isLong)
        {
            CommentTextClip.SetPolicy(PolicyType.Never, PolicyType.Never);
            CommentTextClip.SetMaxContentHeight(-1);
            CommentTextClip.SetMinContentHeight(-1);
            return;
        }

        var targetHeight = Math.Clamp(
            (int)Math.Round(collapsedHeight + (_fullTextHeight - collapsedHeight) * _expandAnimator.Value),
            collapsedHeight,
            _fullTextHeight);
        CommentTextClip.SetPolicy(PolicyType.Never, PolicyType.External);
        CommentTextClip.SetMaxContentHeight(-1);
        CommentTextClip.SetMinContentHeight(targetHeight);
        CommentTextClip.SetMaxContentHeight(targetHeight);
    }

    private double GetLineHeight()
    {
        if (rowContext.CachedLineHeight is { } cached)
            return cached;

        var metrics = CommentTextLabel.GetPangoContext().GetMetrics(null, null);
        var height = metrics.GetHeight();
        if (height <= 0)
            height = metrics.GetAscent() + metrics.GetDescent();

        var lineHeight = height / (double)Constants.SCALE;
        return (rowContext.CachedLineHeight = lineHeight > 1.0 ? lineHeight : 19.0).Value;
    }

    private void UpdateTextExpansionState(bool sameId, bool isTextExpanded)
    {
        var changed = _boundIsTextExpanded != isTextExpanded;
        _boundIsTextExpanded = isTextExpanded;
        var target = isTextExpanded ? 1.0 : 0.0;

        if (!sameId)
        {
            _expandAnimator.SetImmediate(target);
            ApplyClipHeight();
            SyncOverlayState();
            return;
        }

        if (changed)
        {
            SyncOverlayState();
            _expandAnimator.AnimateTo(
                target,
                ExpandAnimationDurationMs,
                Easing.EaseInOutCubic,
                _ =>
                {
                    if (IsRetired) return;
                    ApplyClipHeight();
                    SyncFadeOpacity();
                },
                () =>
                {
                    if (IsRetired) return;
                    ApplyClipHeight();
                    SyncOverlayState();
                });
        }
        else
        {
            SyncOverlayState();
        }
    }

    private void ScheduleOverlaySync()
    {
        if (_pendingOverlaySync || IsRetired)
            return;

        _pendingOverlaySync = true;
        ViewAsync.Idle(() =>
        {
            _pendingOverlaySync = false;
            if (!IsRetired)
                SyncOverlayState();
        });
    }

    private void SyncOverlayState()
    {
        SyncFadeOpacity();
        CommentExpandIcon.SetFromIconName(_boundIsTextExpanded ? "pan-up-symbolic" : "pan-down-symbolic");
        CommentExpandLabel.SetText(_boundIsTextExpanded ? "Collapse" : "Expand");
        CommentExpandButton.SetTooltipText(_boundIsTextExpanded ? "Collapse comment" : "Expand comment");
        UpdatePillVisibility();
        rowContext.ScheduleStickyCollapseUpdate?.Invoke();
    }

    private void SyncFadeOpacity()
    {
        var progress = _expandAnimator.Value;
        var showFade = _isLongComment && !_boundIsEditing && progress < 0.995;
        CommentTextFade.SetVisible(showFade);
        if (showFade)
            CommentTextFade.SetOpacity(Math.Clamp(1.0 - progress, 0.0, 1.0));
    }

    internal bool TryGetBodyBoundsInViewport(Widget viewport, out double top, out double height)
    {
        if (IsRetired || !CommentCardOverlay.ComputeBounds(viewport, out var bounds))
        {
            top = height = 0;
            return false;
        }

        top = bounds.GetY();
        height = bounds.GetHeight();
        return true;
    }

    private void UpdatePillVisibility()
    {
        var shouldShow = _isLongComment && !_boundIsEditing && _isHovered;
        CommentExpandRevealer.SetCanTarget(shouldShow);
        CommentExpandRevealer.SetRevealChild(shouldShow);
        CommentExpandRevealer.SetCssClass("revealed", shouldShow);
    }

    private void SetCommentText(string text, string? prebuiltMarkup)
    {
        try
        {
            CommentTextLabel.SetMarkup(prebuiltMarkup ?? RichLabelMarkup.Build(text));
        }
        catch (Exception)
        {
            CommentTextLabel.SetText(text);
        }
    }

    private static string FormatReplyCount(int replyCount)
    {
        return replyCount == 1 ? "1 reply" : $"{replyCount:N0} replies";
    }

    private MoreMenuControls EnsureMoreMenu()
    {
        if (_moreMenuControls is not null)
            return _moreMenuControls;

        var menuBox = Box.New(Orientation.Vertical, 4);
        menuBox.SetMarginTop(4);
        menuBox.SetMarginBottom(4);
        menuBox.SetMarginStart(4);
        menuBox.SetMarginEnd(4);

        var popover = Popover.New();
        var (editButton, onEdit) = CreateMenuActionButton("document-edit-symbolic", "Edit", null, () =>
        {
            popover.Popdown();
            if (!string.IsNullOrEmpty(BoundCommentId))
                viewModel.BeginEdit(BoundCommentId);
        });
        var (deleteButton, onDelete) = CreateMenuActionButton("user-trash-symbolic", "Delete", "error", () =>
        {
            popover.Popdown();
            CommentActionErrorLabel.SetVisible(false);
            _ = EnsureDeleteConfirmControls();
            CommentDeleteConfirmSlot.SetVisible(true);
        });

        menuBox.Append(editButton);
        menuBox.Append(deleteButton);
        popover.SetChild(menuBox);

        var moreButton = MenuButton.New();
        moreButton.SetValign(Align.Center);
        moreButton.SetIconName("view-more-symbolic");
        moreButton.SetTooltipText("Comment actions");
        moreButton.AddCssClass("flat");
        moreButton.AddCssClass("square");
        moreButton.SetPopover(popover);
        CommentMoreSlot.SetChild(moreButton);

        Lifetime.OnRetire(() =>
        {
            editButton.OnClicked -= onEdit;
            deleteButton.OnClicked -= onDelete;
        });

        return _moreMenuControls = new MoreMenuControls(moreButton, editButton, deleteButton);
    }

    private static (Button Button, SignalHandler<Button> Handler) CreateMenuActionButton(
        string iconName, string labelText, string? extraCssClass, Action onClick)
    {
        var button = Button.New();
        button.SetVisible(false);
        button.AddCssClass("flat");
        if (extraCssClass is not null)
            button.AddCssClass(extraCssClass);

        var row = Box.New(Orientation.Horizontal, 8);
        var icon = Image.NewFromIconName(iconName);
        icon.SetPixelSize(16);
        icon.AccessibleRole = AccessibleRole.Presentation;
        var label = Label.New(labelText);
        label.SetXalign(0);
        row.Append(icon);
        row.Append(label);
        button.SetChild(row);

        SignalHandler<Button> handler = (_, _) => onClick();
        button.OnClicked += handler;
        return (button, handler);
    }

    private GifControls EnsureGifControls()
    {
        if (_gifControls is not null)
            return _gifControls;

        var clamp = Clamp.New();
        clamp.SetHalign(Align.Start);
        clamp.SetValign(Align.Start);
        clamp.SetMaximumSize(MaxGifWidth);
        clamp.SetTighteningThreshold(MaxGifWidth);

        var stack = Stack.New();
        stack.SetHalign(Align.Start);
        stack.SetValign(Align.Start);
        stack.SetHhomogeneous(false);
        stack.SetVhomogeneous(false);
        stack.SetOverflow(Overflow.Hidden);
        stack.SetTransitionType(StackTransitionType.Crossfade);
        stack.SetTransitionDuration(150);

        var loadingBin = Bin.New();
        loadingBin.SetSizeRequest(180, 120);
        loadingBin.SetHalign(Align.Start);
        loadingBin.SetValign(Align.Start);
        loadingBin.AddCssClass("media-skeleton");
        loadingBin.AddCssClass("media-skeleton-rounded");
        stack.AddNamed(loadingBin, MediaStackState.Loading);

        var gifFrame = Overlay.New();
        gifFrame.SetHalign(Align.Start);
        gifFrame.SetValign(Align.Start);
        gifFrame.SetOverflow(Overflow.Hidden);
        gifFrame.AddCssClass("media-gif-frame");
        var sizer = Bin.New();
        gifFrame.SetChild(sizer);
        var picture = Picture.New();
        picture.SetAlternativeText("Comment GIF");
        picture.SetContentFit(ContentFit.Cover);
        picture.SetCanShrink(true);
        gifFrame.AddOverlay(picture);
        stack.AddNamed(gifFrame, MediaStackState.Picture);

        var fallbackBin = Bin.New();
        fallbackBin.SetSizeRequest(180, 120);
        fallbackBin.SetHalign(Align.Start);
        fallbackBin.SetValign(Align.Start);
        fallbackBin.AddCssClass("media-gif-surface");
        var fallbackLabel = Label.New("GIF unavailable");
        fallbackLabel.SetHalign(Align.Center);
        fallbackLabel.SetValign(Align.Center);
        fallbackLabel.AddCssClass("caption");
        fallbackLabel.AddCssClass("dimmed");
        fallbackBin.SetChild(fallbackLabel);
        stack.AddNamed(fallbackBin, MediaStackState.Fallback);

        clamp.SetChild(stack);
        CommentGifSlot.SetChild(clamp);
        return _gifControls = new GifControls(stack, sizer, picture);
    }

    private DeleteConfirmControls EnsureDeleteConfirmControls()
    {
        if (_deleteConfirmControls is not null)
            return _deleteConfirmControls;

        var box = Box.New(Orientation.Horizontal, 8);
        var promptLabel = Label.New("Delete this comment?");
        promptLabel.SetXalign(0);
        promptLabel.SetHexpand(true);
        promptLabel.AddCssClass("caption");
        promptLabel.AddCssClass("dimmed");

        var cancelButton = Button.NewWithLabel("Cancel");
        cancelButton.AddCssClass("comment-composer-button");
        SignalHandler<Button> onCancel = (_, _) => CommentDeleteConfirmSlot.SetVisible(false);
        cancelButton.OnClicked += onCancel;

        var (confirmButton, confirmStack, unbindConfirm) = CommentComposerWidget.CreateLoadingActionButton(
            "Delete", "destructive-action", true, 14, () =>
            {
                if (!string.IsNullOrEmpty(BoundCommentId))
                    viewModel.DeleteCommentAsync(BoundCommentId).FireAndForget(Logger);
            });

        box.Append(promptLabel);
        box.Append(cancelButton);
        box.Append(confirmButton);
        CommentDeleteConfirmSlot.SetChild(box);

        Lifetime.OnRetire(() =>
        {
            cancelButton.OnClicked -= onCancel;
            unbindConfirm();
        });

        return _deleteConfirmControls = new DeleteConfirmControls(cancelButton, confirmButton, confirmStack);
    }

    private CommentComposerWidget EnsureEditComposer()
    {
        if (_editComposer is not null)
            return _editComposer;

        _editComposer = new CommentComposerWidget(
            "Save",
            54,
            140,
            text =>
            {
                if (!string.IsNullOrEmpty(BoundCommentId))
                    viewModel.SaveEditAsync(BoundCommentId, text).FireAndForget(Logger);
            },
            () =>
            {
                if (!string.IsNullOrEmpty(BoundCommentId))
                    viewModel.CancelEdit(BoundCommentId);
            });
        CommentEditSlot.SetChild(_editComposer.Root);
        return _editComposer;
    }

    private CommentComposerWidget EnsureReplyComposer()
    {
        if (_replyComposer is not null)
            return _replyComposer;

        _replyComposer = new CommentComposerWidget(
            "Reply",
            44,
            120,
            text =>
            {
                if (!string.IsNullOrEmpty(BoundCommentId))
                    viewModel.PostReplyAsync(BoundCommentId, text, account?.DisplayName, account?.AvatarUrl)
                        .FireAndForget(Logger);
            },
            () =>
            {
                if (!string.IsNullOrEmpty(BoundCommentId))
                    viewModel.CancelReply(BoundCommentId);
            },
            text =>
            {
                if (!string.IsNullOrEmpty(BoundCommentId))
                    viewModel.UpdateReplyDraft(BoundCommentId, text);
            },
            "Add a reply…",
            24,
            containerCssClass: "comment-reply-box");
        CommentReplyRevealer.SetChild(_replyComposer.Root);
        return _replyComposer;
    }

    private sealed record MoreMenuControls(MenuButton MoreButton, Button EditButton, Button DeleteButton);

    private sealed record GifControls(Stack Stack, Bin Sizer, Picture Picture);

    private sealed record DeleteConfirmControls(Button CancelButton, Button ConfirmButton, Stack ConfirmStack);
}