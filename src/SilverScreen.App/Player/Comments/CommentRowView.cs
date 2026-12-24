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

    private IReadOnlyList<string> _boundAncestorCommentIds = [];
    private IReadOnlyList<bool> _boundAncestorHasMoreSiblings = [];
    private string? _boundAvatarUrl;
    private int _boundDepth;
    private string? _boundGifUrl;
    private bool _boundIsCollapsing;
    private bool _boundIsEditing;
    private bool _boundIsFirstSibling = true;
    private bool _boundIsLastInThread = true;
    private bool _boundIsLastSibling = true;
    private bool _boundIsPostingReply;
    private bool _boundIsReplying;
    private bool _boundIsTextExpanded;
    private string? _boundLoadMoreRepliesParentId;
    private string? _boundText;
    private string? _boundThreadRootCommentId;
    private AnimatedImage? _commentGif;
    private DeleteConfirmControls? _deleteConfirmControls;
    private EditControls? _editControls;
    private TimedAnimation? _expandAnimation;
    private double _expandProgress;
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
    private ReplyControls? _replyControls;
    private bool _resetScheduled;
    private bool _suppressReplyBufferChanged;

    internal string? BoundCommentId => TryGetViewModel(out var state) ? state.Comment.Id : null;
    internal bool IsLongAndExpanded => _isLongComment && _boundIsTextExpanded && !_boundIsEditing;

    protected override void OnInitialized()
    {
        rowContext.RegisterRow(this);

        CommentTreeGutter.SetDrawFunc(DrawTreeLines);
        DisableInnerScrollCapture(CommentTextClip);

        if (CommentTextClip.Vadjustment is { } textVadj)
        {
            SignalHandler<Adjustment> onChanged = OnTextClipAdjustmentChanged;
            textVadj.OnChanged += onChanged;
            Lifetime.OnRetire(() => textVadj.OnChanged -= onChanged);
        }

        CommentTreeGutter.SetCursorFromName("pointer");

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
            OnCardMotionEnter();
        SignalHandler<EventControllerMotion> onLeave = (_, _) => OnCardMotionLeave();
        cardMotion.OnEnter += onEnter;
        cardMotion.OnLeave += onLeave;
        CommentCard.AddController(cardMotion);

        Lifetime.OnRetire(() =>
        {
            ClearHoveredRail();
            rowContext.UnregisterRow(this);
            FlushUnbindReset();
            CancelExpandAnimation();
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
        else if (_pendingResetCommentId is not null) FlushUnbindReset();

        var gifUrl = rowState.Comment.GifUrl;
        var preserveGif = sameCommentRebind &&
                          _commentGif is not null &&
                          _gifLoaded &&
                          !string.IsNullOrEmpty(gifUrl) &&
                          string.Equals(_boundGifUrl, gifUrl, StringComparison.Ordinal);

        if (!preserveGif && (_commentGif is not null || gifUrl is null))
            DisposeGifNow();

        ApplyRowState(rowState);

        Bindings.Observe(rowContext, static ctx => ctx.ComposerAvatarTexture, texture =>
        {
            if (_boundIsReplying)
                ApplyReplyAvatar(texture);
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
                    UpdateReplyAvailability(current);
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
        UpdateManagementControls(
            comment,
            sameId,
            rowState.CanEdit,
            rowState.CanDelete,
            rowState.IsEditing,
            rowState.IsSavingEdit,
            rowState.EditError,
            rowState.IsDeleting,
            rowState.DeleteError);

        _boundDepth = Math.Max(0, rowState.Depth);
        _boundIsFirstSibling = rowState.IsFirstSibling;
        _boundIsLastSibling = rowState.IsLastSibling;
        _boundIsLastInThread = rowState.IsLastInThread;
        _boundThreadRootCommentId = rowState.ThreadRootCommentId;
        _boundAncestorHasMoreSiblings = rowState.AncestorHasMoreSiblings ?? [];
        _boundAncestorCommentIds = rowState.AncestorCommentIds ?? [];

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
            var gutterWidth = RailLeadingMargin + effectiveDepth * RailWidth;
            CommentTreeGutter.SetContentWidth(gutterWidth);
            CommentTreeGutter.QueueDraw();
        }

        UpdateCardShapeClasses(isTopLevel, rowState.IsLastInThread);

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
        if (rowState.IsTranslated)
            CommentTranslateButton.AddCssClass("accent");
        else
            CommentTranslateButton.RemoveCssClass("accent");

        CommentTranslateButton.SetTooltipText(rowState.IsTranslating
            ? "Translating…"
            : !string.IsNullOrWhiteSpace(rowState.TranslationError)
                ? rowState.TranslationError
                : rowState.IsTranslated
                    ? "Show original"
                    : "Translate comment");

        _boundLoadMoreRepliesParentId = rowState.LoadMoreRepliesParentId;
        var showLoadMore = !string.IsNullOrEmpty(rowState.LoadMoreRepliesParentId);
        CommentLoadMoreRepliesButton.SetVisible(showLoadMore);
        CommentLoadMoreRepliesButton.SetSensitive(!rowState.IsLoadingMoreReplies);
        CommentLoadMoreRepliesStack.VisibleChildName = rowState.IsLoadingMoreReplies ? "loading" : "idle";
        if (showLoadMore)
            CommentLoadMoreRepliesLabel.SetText(rowState.LoadMoreRepliesRemainingCount > 0
                ? $"Load more replies ({rowState.LoadMoreRepliesRemainingCount:N0} remaining)"
                : "Load more replies");

        var showNestedToggle = !isTopLevel &&
                               (rowState.ReplyCount > 0 || rowState.HasMoreReplies) &&
                               (!rowState.RepliesExpanded || rowState.IsLoadingReplies);
        var showFooterBar =
            isTopLevel &&
            (rowState.ReplyCount > 0 || rowState.HasMoreReplies) &&
            rowState.IsLastInThread;
        CommentRepliesButton.SetVisible(showFooterBar);
        var footerLoading = isTopLevel && rowState.IsLoadingReplies;
        CommentRepliesButton.SetSensitive(!footerLoading);
        CommentRepliesIconStack.VisibleChildName = footerLoading ? "loading" : "idle";
        if (showFooterBar)
        {
            CommentRepliesChevron.SetFromIconName("pan-down-symbolic");
            CommentRepliesLabel.SetText(rowState.ReplyCount > 0
                ? $"Show {FormatReplyCount(rowState.ReplyCount)}"
                : "Show replies");
        }
        else
        {
            CommentRepliesLabel.SetText(string.Empty);
        }

        CommentThreadDivider.SetVisible(isTopLevel && !rowState.IsLastInThread);

        CommentNestedRepliesButton.SetVisible(showNestedToggle);
        CommentNestedRepliesButton.SetSensitive(!rowState.IsLoadingReplies);
        CommentNestedRepliesIconStack.VisibleChildName = rowState.IsLoadingReplies ? "loading" : "idle";
        if (showNestedToggle)
        {
            CommentNestedRepliesChevron.SetFromIconName("pan-down-symbolic");
            CommentNestedRepliesLabel.SetText(rowState.ReplyCount > 0
                ? $"Show {FormatReplyCount(rowState.ReplyCount)}"
                : "Show replies");
        }
        else
        {
            CommentNestedRepliesLabel.SetText(string.Empty);
        }

        CommentInlineActionsBox.SetVisible(showNestedToggle);

        _boundIsCollapsing = rowState.IsCollapsing;
        if (rowState.IsCollapsing)
        {
            _pendingEnterReveal = false;
            CommentRowRevealer.SetTransitionDuration(RowTransitionDurationMs);
            CommentRowRevealer.SetRevealChild(false);
        }
        else if (!sameId && rowContext.ConsumePendingEnter(comment.Id))
        {
            _pendingEnterReveal = true;
            CommentRowRevealer.SetTransitionDuration(0);
            CommentRowRevealer.SetRevealChild(false);
            var enterCommentId = comment.Id;
            ViewAsync.Idle(() =>
            {
                if (IsRetired || !_pendingEnterReveal || _boundIsCollapsing ||
                    !string.Equals(BoundCommentId, enterCommentId, StringComparison.Ordinal))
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

        UpdateReplyControls(
            sameId,
            rowState.CanReply && (account?.HasManualSession ?? true),
            rowState.IsReplying,
            rowState.IsPostingReply,
            rowState.ReplyDraft,
            rowState.ReplyError,
            rowContext.ComposerAvatarTexture);
    }

    private void UpdateReplyAvailability(CommentRowState rowState)
    {
        var allowReply = rowState.CanReply && (account?.HasManualSession ?? true);
        CommentReplyButton.SetVisible(allowReply);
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
        _lastBoundCommentId = null;
        _boundText = null;
        _boundLoadMoreRepliesParentId = null;
        _boundThreadRootCommentId = null;
        _boundDepth = 0;
        _boundIsCollapsing = false;
        _pendingEnterReveal = false;
        CommentRowRevealer.SetTransitionDuration(0);
        CommentRowRevealer.SetRevealChild(true);
        CommentRowRevealer.SetTransitionDuration(RowTransitionDurationMs);
        _boundIsEditing = false;
        _boundIsPostingReply = false;
        _boundIsReplying = false;
        _boundIsTextExpanded = false;
        _isHovered = false;
        _isLongComment = false;
        _fullTextHeight = 0;
        _expandProgress = 0.0;
        CancelExpandAnimation();
        CommentTextClip.SetPolicy(PolicyType.Never, PolicyType.Never);
        CommentTextClip.SetMaxContentHeight(-1);
        CommentTextClip.SetMinContentHeight(-1);
        CommentTextFade.SetVisible(false);
        CommentTextFade.SetOpacity(1.0);
        CommentExpandRevealer.SetRevealChild(false);
        CommentExpandRevealer.RemoveCssClass("revealed");
        CommentExpandRevealer.SetCanTarget(false);
        CommentBodyOverlay.SetVisible(true);
        ClearHoveredRail();
        _boundIsFirstSibling = true;
        _boundIsLastSibling = true;
        _boundIsLastInThread = true;
        _boundAncestorHasMoreSiblings = [];
        _boundAncestorCommentIds = [];
        CommentCard.RemoveCssClass("comment-row-top");
        CommentCard.RemoveCssClass("comment-row-middle");
        CommentCard.RemoveCssClass("comment-row-bottom");
        CommentTreeGutter.SetVisible(false);
        CommentAvatarStack.SetSizeRequest(TopLevelAvatarSize, TopLevelAvatarSize);
        CommentAvatarPicture.SetSize(TopLevelAvatarSize);
        CommentReplyToLabel.SetVisible(false);
        CommentReplyToLabel.SetText(string.Empty);
        CommentContentBox.SetMarginStart(12);
        CommentContentBox.SetMarginTop(12);
        CommentContentBox.SetMarginBottom(12);
        CommentAuthorLabel.SetText(string.Empty);
        CommentPublishedTimeLabel.SetText(string.Empty);
        CommentPublishedTimeLabel.SetVisible(false);
        CommentTextLabel.SetText(string.Empty);
        CommentTranslateButton.SetVisible(false);
        CommentTranslateButton.SetSensitive(true);
        CommentTranslateStack.VisibleChildName = "idle";
        CommentTranslateButton.RemoveCssClass("accent");
        CommentHeaderLikesLabel.SetText(string.Empty);
        CommentLikeIcon.SetFromResource("/giral/SilverScreen/Assets/like-symbolic.svg");
        CommentLikeButton.SetSensitive(true);
        CommentLikeButton.RemoveCssClass("accent");
        CommentLikeButton.SetTooltipText("Like comment");
        CommentThreadDivider.SetVisible(false);
        CommentRepliesButton.SetVisible(false);
        CommentRepliesButton.SetSensitive(true);
        CommentRepliesIconStack.VisibleChildName = "idle";
        CommentRepliesLabel.SetText(string.Empty);
        CommentNestedRepliesButton.SetVisible(false);
        CommentNestedRepliesButton.SetSensitive(true);
        CommentNestedRepliesIconStack.VisibleChildName = "idle";
        CommentNestedRepliesLabel.SetText(string.Empty);
        CommentLoadMoreRepliesButton.SetVisible(false);
        CommentLoadMoreRepliesButton.SetSensitive(true);
        CommentLoadMoreRepliesStack.VisibleChildName = "idle";
        CommentInlineActionsBox.SetVisible(false);
        CommentMoreSlot.SetVisible(false);
        if (_moreMenuControls is { } moreMenu)
        {
            moreMenu.MoreButton.SetSensitive(true);
            moreMenu.EditButton.SetVisible(false);
            moreMenu.DeleteButton.SetVisible(false);
        }

        CommentEditSlot.SetVisible(false);
        if (_editControls is { } editControls)
        {
            editControls.TextView.SetSensitive(true);
            editControls.TextView.Buffer?.SetText(string.Empty, 0);
            editControls.ErrorLabel.SetVisible(false);
            editControls.ErrorLabel.SetText(string.Empty);
            editControls.SaveStack.VisibleChildName = "idle";
            editControls.SaveButton.SetSensitive(false);
            editControls.CancelButton.SetSensitive(true);
        }

        CommentDeleteConfirmSlot.SetVisible(false);
        if (_deleteConfirmControls is { } deleteControls)
        {
            deleteControls.ConfirmStack.VisibleChildName = "idle";
            deleteControls.ConfirmButton.SetSensitive(true);
            deleteControls.CancelButton.SetSensitive(true);
        }

        CommentActionErrorLabel.SetVisible(false);
        CommentActionErrorLabel.SetText(string.Empty);
        CommentReplyButton.SetVisible(false);
        CommentReplyButton.SetSensitive(true);
        CommentReplyButton.RemoveCssClass("accent");
        CommentReplyRevealer.SetRevealChild(false);
        if (_replyControls is { } replyControls)
        {
            ApplyReplyAvatar(null);
            _suppressReplyBufferChanged = true;
            try
            {
                replyControls.TextView.Buffer?.SetText(string.Empty, 0);
            }
            finally
            {
                _suppressReplyBufferChanged = false;
            }

            replyControls.TextView.SetSensitive(true);
            replyControls.PlaceholderLabel.SetVisible(true);
            replyControls.ErrorLabel.SetVisible(false);
            replyControls.ErrorLabel.SetText(string.Empty);
            replyControls.CancelButton.SetSensitive(true);
            replyControls.SubmitStack.VisibleChildName = "idle";
            replyControls.SubmitButton.SetSensitive(false);
        }
    }

    private void DisposeGifNow()
    {
        _boundGifUrl = null;
        _gifLoaded = false;
        _commentGif?.Dispose();
        _commentGif = null;
        CommentGifSlot.SetVisible(false);
        if (_gifControls is { } gifControls)
        {
            gifControls.Sizer.SetSizeRequest(-1, -1);
            gifControls.Picture.SetPaintable(null);
            gifControls.Stack.VisibleChildName = MediaStackState.Loading;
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
        CommentAvatarStack.VisibleChildName = MediaStackState.Loading;

        var cts = new CancellationTokenSource();
        _avatarCts = cts;
        LoadAndApplyAvatarAsync(avatarUrl, cts).FireAndForget(Logger);
    }

    private async Task LoadAndApplyAvatarAsync(string avatarUrl, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        Paintable? paintable;
        try
        {
            paintable = await LoadAvatarAsync(avatarUrl, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var texture = paintable as Texture;
        if (IsRetired || !ReferenceEquals(_avatarCts, cts))
        {
            texture?.Dispose();
            return;
        }

        _avatarCts = null;
        cts.Dispose();

        if (texture is null)
        {
            _avatarLoaded = false;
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
            ShowCommentGifUnavailable();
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
                    ShowCommentGifUnavailable();
                    return;
                }

                var animation = new AnimatedImage(gifControls.Picture);
                _commentGif = animation;
                animation.PlaybackFailed += OnCommentGifPlaybackFailed;
                await animation.LoadAsync(image.LocalPath, ct);
                ct.ThrowIfCancellationRequested();
                _gifLoaded = true;
                ApplyGifDisplaySize(gifControls.Picture.Paintable);
                gifControls.Stack.VisibleChildName = MediaStackState.Picture;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                OnCommentGifPlaybackFailed(this, ex);
            }
        });
    }

    private void OnCommentGifPlaybackFailed(object? sender, Exception error)
    {
        Logger.Debug(error, "Failed to display comment GIF");
        ShowCommentGifUnavailable();
    }

    private void ShowCommentGifUnavailable()
    {
        var gifControls = EnsureGifControls();
        CommentGifSlot.SetVisible(true);
        gifControls.Stack.VisibleChildName = MediaStackState.Fallback;
    }

    private async Task<Paintable?> LoadAvatarAsync(string? avatarUrl, CancellationToken ct)
    {
        if (thumbnails is null || string.IsNullOrWhiteSpace(avatarUrl))
            return null;

        try
        {
            var thumbnail = await thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (thumbnail is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(thumbnail.LocalPath, AvatarSize, AvatarSize, ct)
                .ConfigureAwait(false);
            return pixbuf is not null ? Texture.NewForPixbuf(pixbuf) : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed comment avatar load");
            return null;
        }
    }

    private bool OnCommentTextActivateLink(Label.ActivateLinkSignalArgs args)
    {
        return linkRouter.Activate(args.Uri);
    }

    private void OnRepliesButtonClicked()
    {
        var targetId = _boundDepth == 0 ? BoundCommentId : _boundThreadRootCommentId;
        if (targetId is not null)
            viewModel.ToggleReplies(targetId);
    }

    private void OnNestedRepliesButtonClicked()
    {
        if (BoundCommentId is { } commentId)
            viewModel.ToggleReplies(commentId);
    }

    private void OnLoadMoreRepliesButtonClicked()
    {
        if (_boundLoadMoreRepliesParentId is { } parentId)
            viewModel.LoadMoreRepliesAsync(parentId).FireAndForget(Logger);
    }

    private void OnTranslateButtonClicked()
    {
        if (BoundCommentId is { } commentId)
            viewModel.ToggleTranslationAsync(commentId).FireAndForget(Logger);
    }

    private void UpdateManagementControls(
        YouTubeComment comment,
        bool sameId,
        bool canEdit,
        bool canDelete,
        bool isEditing,
        bool isSavingEdit,
        string? editError,
        bool isDeleting,
        string? deleteError)
    {
        var showMore = canEdit || canDelete;
        CommentMoreSlot.SetVisible(showMore);
        if (showMore)
        {
            var moreMenu = EnsureMoreMenu();
            moreMenu.EditButton.SetVisible(canEdit);
            moreMenu.DeleteButton.SetVisible(canDelete);
            moreMenu.MoreButton.SetSensitive(!isEditing && !isDeleting);
        }

        if (!sameId)
            CommentDeleteConfirmSlot.SetVisible(false);

        if (isDeleting)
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

        var hasDeleteError = !string.IsNullOrWhiteSpace(deleteError);
        CommentActionErrorLabel.SetVisible(hasDeleteError);
        CommentActionErrorLabel.SetText(deleteError ?? string.Empty);

        var wasEditing = _boundIsEditing;
        _boundIsEditing = isEditing;

        CommentEditSlot.SetVisible(isEditing);
        if (isEditing)
            UpdatePillVisibility();

        if (isEditing)
        {
            var editControls = EnsureEditControls();
            if (!sameId || !wasEditing)
            {
                editControls.TextView.Buffer?.SetText(comment.Text, -1);
                editControls.TextView.GrabFocus();
            }

            editControls.TextView.SetSensitive(!isSavingEdit);
            editControls.CancelButton.SetSensitive(!isSavingEdit);
            editControls.SaveStack.VisibleChildName = isSavingEdit ? "loading" : "idle";
            UpdateEditSaveSensitivity(isSavingEdit);

            var hasEditError = !string.IsNullOrWhiteSpace(editError);
            editControls.ErrorLabel.SetVisible(hasEditError);
            editControls.ErrorLabel.SetText(editError ?? string.Empty);
        }
        else if (_editControls is { } editControls)
        {
            editControls.ErrorLabel.SetVisible(false);
            editControls.ErrorLabel.SetText(string.Empty);
        }
    }

    private void OnEditBufferChanged(TextBuffer sender, EventArgs args)
    {
        if (_editControls is { } editControls)
            UpdateEditSaveSensitivity(!editControls.TextView.Sensitive);
    }

    private void UpdateEditSaveSensitivity(bool isSaving)
    {
        if (_editControls is not { } editControls)
            return;

        var buffer = editControls.TextView.Buffer;
        if (buffer is null)
        {
            editControls.SaveButton.SetSensitive(false);
            return;
        }

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        editControls.SaveButton.SetSensitive(!isSaving && !string.IsNullOrWhiteSpace(text));
    }

    private void OnEditButtonClicked()
    {
        _moreMenuControls?.Popover.Popdown();
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.BeginEdit(BoundCommentId);
    }

    private void OnEditCancelClicked()
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.CancelEdit(BoundCommentId);
    }

    private void OnEditSaveClicked()
    {
        if (string.IsNullOrEmpty(BoundCommentId) || _editControls?.TextView.Buffer is not { } buffer)
            return;

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        if (!string.IsNullOrWhiteSpace(text))
            viewModel.SaveEditAsync(BoundCommentId, text).FireAndForget(Logger);
    }

    private void OnDeleteButtonClicked()
    {
        _moreMenuControls?.Popover.Popdown();
        CommentActionErrorLabel.SetVisible(false);
        _ = EnsureDeleteConfirmControls();
        CommentDeleteConfirmSlot.SetVisible(true);
    }

    private void OnDeleteCancelClicked()
    {
        CommentDeleteConfirmSlot.SetVisible(false);
    }

    private void OnDeleteConfirmClicked()
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.DeleteCommentAsync(BoundCommentId).FireAndForget(Logger);
    }

    private void UpdateReplyControls(
        bool sameId,
        bool canReply,
        bool isReplying,
        bool isPostingReply,
        string? replyDraft,
        string? replyError,
        Texture? replyAvatarTexture)
    {
        CommentReplyButton.SetVisible(canReply);
        CommentReplyButton.SetSensitive(!isPostingReply);
        if (isReplying)
            CommentReplyButton.AddCssClass("accent");
        else
            CommentReplyButton.RemoveCssClass("accent");

        var wasReplying = _boundIsReplying;
        _boundIsReplying = isReplying;
        _boundIsPostingReply = isPostingReply;

        if (!isReplying)
        {
            CommentReplyRevealer.SetRevealChild(false);
            if (_replyControls is { } existingReply)
            {
                existingReply.ErrorLabel.SetVisible(false);
                existingReply.ErrorLabel.SetText(string.Empty);
            }

            return;
        }

        var replyControls = EnsureReplyControls();
        CommentReplyRevealer.SetRevealChild(true);
        ApplyReplyAvatar(replyAvatarTexture);

        if (!sameId || !wasReplying)
        {
            var initialText = replyDraft ?? string.Empty;
            var buffer = replyControls.TextView.Buffer;
            if (buffer is not null)
            {
                _suppressReplyBufferChanged = true;
                try
                {
                    buffer.SetText(initialText, -1);
                    buffer.GetEndIter(out var endIter);
                    buffer.PlaceCursor(endIter);
                }
                finally
                {
                    _suppressReplyBufferChanged = false;
                }
            }

            replyControls.TextView.GrabFocus();
        }

        replyControls.TextView.SetSensitive(!isPostingReply);
        replyControls.CancelButton.SetSensitive(!isPostingReply);
        replyControls.SubmitStack.VisibleChildName = isPostingReply ? "loading" : "idle";
        UpdateReplyInputState(isPostingReply);

        var hasReplyError = !string.IsNullOrWhiteSpace(replyError);
        replyControls.ErrorLabel.SetVisible(hasReplyError);
        replyControls.ErrorLabel.SetText(replyError ?? string.Empty);
    }

    private void OnReplyBufferChanged(TextBuffer sender, EventArgs args)
    {
        if (_suppressReplyBufferChanged)
            return;

        var text = UpdateReplyInputState(_boundIsPostingReply);
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.UpdateReplyDraft(BoundCommentId, text);
    }

    private string UpdateReplyInputState(bool isPosting)
    {
        if (_replyControls is not { } replyControls)
            return string.Empty;

        var buffer = replyControls.TextView.Buffer;
        if (buffer is null)
        {
            replyControls.PlaceholderLabel.SetVisible(true);
            replyControls.SubmitButton.SetSensitive(false);
            return string.Empty;
        }

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        replyControls.PlaceholderLabel.SetVisible(string.IsNullOrEmpty(text));
        replyControls.SubmitButton.SetSensitive(!isPosting && !string.IsNullOrWhiteSpace(text));
        return text;
    }

    private void ApplyGifDisplaySize(Paintable? paintable)
    {
        if (_gifControls is not { } gifControls)
            return;

        if (paintable is null)
        {
            gifControls.Sizer.SetSizeRequest(180, 120);
            return;
        }

        var intrinsicWidth = paintable.GetIntrinsicWidth();
        var intrinsicHeight = paintable.GetIntrinsicHeight();
        if (intrinsicWidth <= 0 || intrinsicHeight <= 0)
        {
            gifControls.Sizer.SetSizeRequest(180, 120);
            return;
        }

        var scale = Math.Min(1.0,
            Math.Min((double)MaxGifWidth / intrinsicWidth, (double)MaxGifHeight / intrinsicHeight));
        var fittedWidth = Math.Max(1, (int)Math.Round(intrinsicWidth * scale));
        var fittedHeight = Math.Max(1, (int)Math.Round(intrinsicHeight * scale));
        gifControls.Sizer.SetSizeRequest(fittedWidth, fittedHeight);
    }

    private void ApplyReplyAvatar(Texture? texture)
    {
        if (_replyControls is not { } replyControls)
            return;

        replyControls.AvatarPicture.CustomImage = texture!;
        replyControls.AvatarStack.VisibleChildName = texture is not null
            ? MediaStackState.Picture
            : MediaStackState.Fallback;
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

    private void OnReplyCancelClicked()
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.CancelReply(BoundCommentId);
    }

    private void OnReplySubmitClicked()
    {
        if (string.IsNullOrEmpty(BoundCommentId) || _replyControls?.TextView.Buffer is not { } buffer)
            return;

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        if (!string.IsNullOrWhiteSpace(text))
            viewModel.PostReplyAsync(BoundCommentId, text, account?.DisplayName, account?.AvatarUrl)
                .FireAndForget(Logger);
    }

    private void UpdateLikeButton(YouTubeComment comment)
    {
        CommentHeaderLikesLabel.SetText(PresentationFormatting.FormatCount(comment.LikeCount));
        CommentLikeButton.SetSensitive(comment.CanLike);
        CommentLikeButton.SetTooltipText(comment.IsLiked ? "Unlike comment" : "Like comment");
        CommentLikeIcon.SetFromResource(comment.IsLiked
            ? "/giral/SilverScreen/Assets/liked-symbolic.svg"
            : "/giral/SilverScreen/Assets/like-symbolic.svg");

        if (comment.IsLiked)
            CommentLikeButton.AddCssClass("accent");
        else
            CommentLikeButton.RemoveCssClass("accent");
    }

    private void OnLikeButtonClicked()
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.ToggleLikeAsync(BoundCommentId).FireAndForget(Logger);
    }

    private void UpdateCardShapeClasses(bool isTopLevel, bool isLastInThread)
    {
        CommentCard.RemoveCssClass("comment-row-top");
        CommentCard.RemoveCssClass("comment-row-middle");
        CommentCard.RemoveCssClass("comment-row-bottom");

        switch (isTopLevel)
        {
            case true when !isLastInThread:
                CommentCard.AddCssClass("comment-row-top");
                break;
            case false when !isLastInThread:
                CommentCard.AddCssClass("comment-row-middle");
                break;
            case false when isLastInThread:
                CommentCard.AddCssClass("comment-row-bottom");
                break;
        }
    }

    private string? ResolveRailTargetId(int visualColumn)
    {
        if (_boundAncestorCommentIds.Count == 0 || visualColumn < 0)
            return null;

        if (_boundAncestorCommentIds.Count <= MaxVisualDepth)
            return visualColumn < _boundAncestorCommentIds.Count ? _boundAncestorCommentIds[visualColumn] : null;

        if (visualColumn >= MaxVisualDepth - 1)
            return _boundAncestorCommentIds[^1];

        return _boundAncestorCommentIds[visualColumn];
    }

    private string? ResolveRailTargetIdAtX(double x)
    {
        var effectiveDepth = Math.Min(_boundDepth, MaxVisualDepth);
        if (effectiveDepth <= 0)
            return null;

        var col = (int)Math.Floor((x - RailLeadingMargin) / RailWidth);
        col = Math.Clamp(col, 0, effectiveDepth - 1);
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
        if (IsRetired)
            return;

        var targetId = ResolveRailTargetIdAtX(x);
        if (string.IsNullOrEmpty(targetId))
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
            var targetId = ResolveRailTargetId(col);
            var isHovered = !string.IsNullOrEmpty(hoveredTargetId) &&
                            string.Equals(hoveredTargetId, targetId, StringComparison.Ordinal);

            if (isHovered)
            {
                if (hasAccent)
                    cr.SetSourceRgba(accent.Red, accent.Green, accent.Blue, 0.85);
                else if (hasFg)
                    cr.SetSourceRgba(fg.Red, fg.Green, fg.Blue, 0.55);
                else
                    cr.SetSourceRgba(0.3, 0.6, 1.0, 0.85);
                cr.LineWidth = 2.5;
            }
            else
            {
                if (hasFg)
                    cr.SetSourceRgba(fg.Red, fg.Green, fg.Blue, 0.16);
                else
                    cr.SetSourceRgba(0.5, 0.5, 0.5, 0.25);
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

    private void OnExpandCollapseButtonClicked()
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            viewModel.ToggleCommentTextExpanded(BoundCommentId);
    }

    private void OnCardMotionEnter()
    {
        if (IsRetired || _isHovered)
            return;

        _isHovered = true;
        UpdatePillVisibility();
    }

    private void OnCardMotionLeave()
    {
        if (IsRetired || !_isHovered)
            return;

        _isHovered = false;
        UpdatePillVisibility();
    }

    private static void DisableInnerScrollCapture(ScrolledWindow scrolledWindow)
    {
        var controllers = scrolledWindow.ObserveControllers();
        var count = controllers.GetNItems();
        for (uint i = 0; i < count; i++)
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

        var targetHeight = (int)Math.Round(collapsedHeight + (_fullTextHeight - collapsedHeight) * _expandProgress);
        targetHeight = Math.Clamp(targetHeight, collapsedHeight, _fullTextHeight);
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
        var resolved = lineHeight > 1.0 ? lineHeight : 19.0;
        rowContext.CachedLineHeight = resolved;
        return resolved;
    }

    private void UpdateTextExpansionState(bool sameId, bool isTextExpanded)
    {
        var changed = _boundIsTextExpanded != isTextExpanded;
        _boundIsTextExpanded = isTextExpanded;
        var target = isTextExpanded ? 1.0 : 0.0;

        if (!sameId)
        {
            CancelExpandAnimation();
            _expandProgress = target;
            ApplyClipHeight();
            SyncOverlayState();
            return;
        }

        if (changed)
            AnimateExpandTo(target);
        else
            SyncOverlayState();
    }

    private void AnimateExpandTo(double target)
    {
        CancelExpandAnimation();

        if (Math.Abs(_expandProgress - target) < 0.001)
        {
            _expandProgress = target;
            ApplyClipHeight();
            SyncOverlayState();
            return;
        }

        var animTarget = CallbackAnimationTarget.New(value =>
        {
            if (IsRetired)
                return;

            _expandProgress = value;
            ApplyClipHeight();
            SyncFadeOpacity();
        });

        var animation = TimedAnimation.New(
            CommentTextClip,
            _expandProgress,
            target,
            ExpandAnimationDurationMs,
            animTarget);
        animation.SetEasing(Easing.EaseInOutCubic);
        animation.OnDone += (_, _) =>
        {
            if (IsRetired)
                return;

            _expandProgress = target;
            _expandAnimation = null;
            ApplyClipHeight();
            SyncOverlayState();
        };

        _expandAnimation = animation;
        SyncOverlayState();
        animation.Play();
    }

    private void CancelExpandAnimation()
    {
        if (_expandAnimation is not { } animation)
            return;

        _expandAnimation = null;
        animation.Pause();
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
        var showFade = _isLongComment && !_boundIsEditing && _expandProgress < 0.995;
        CommentTextFade.SetVisible(showFade);
        if (showFade)
            CommentTextFade.SetOpacity(Math.Clamp(1.0 - _expandProgress, 0.0, 1.0));
    }

    internal bool TryGetBodyBoundsInViewport(Widget viewport, out double top, out double height)
    {
        if (IsRetired || !CommentCardOverlay.ComputeBounds(viewport, out var bounds))
        {
            top = 0;
            height = 0;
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
        if (shouldShow)
            CommentExpandRevealer.AddCssClass("revealed");
        else
            CommentExpandRevealer.RemoveCssClass("revealed");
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

        var editButton = Button.New();
        editButton.SetVisible(false);
        editButton.AddCssClass("flat");
        var editRow = Box.New(Orientation.Horizontal, 8);
        var editIcon = Image.NewFromIconName("document-edit-symbolic");
        editIcon.SetPixelSize(16);
        editIcon.AccessibleRole = AccessibleRole.Presentation;
        var editLabel = Label.New("Edit");
        editLabel.SetXalign(0);
        editRow.Append(editIcon);
        editRow.Append(editLabel);
        editButton.SetChild(editRow);
        SignalHandler<Button> onEdit = (_, _) => OnEditButtonClicked();
        editButton.OnClicked += onEdit;

        var deleteButton = Button.New();
        deleteButton.SetVisible(false);
        deleteButton.AddCssClass("flat");
        deleteButton.AddCssClass("error");
        var deleteRow = Box.New(Orientation.Horizontal, 8);
        var deleteIcon = Image.NewFromIconName("user-trash-symbolic");
        deleteIcon.SetPixelSize(16);
        deleteIcon.AccessibleRole = AccessibleRole.Presentation;
        var deleteLabel = Label.New("Delete");
        deleteLabel.SetXalign(0);
        deleteRow.Append(deleteIcon);
        deleteRow.Append(deleteLabel);
        deleteButton.SetChild(deleteRow);
        SignalHandler<Button> onDelete = (_, _) => OnDeleteButtonClicked();
        deleteButton.OnClicked += onDelete;

        menuBox.Append(editButton);
        menuBox.Append(deleteButton);

        var popover = Popover.New();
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

        _moreMenuControls = new MoreMenuControls(moreButton, popover, editButton, deleteButton);
        return _moreMenuControls;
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
        picture.SetHalign(Align.Fill);
        picture.SetValign(Align.Fill);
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
        fallbackLabel.AddCssClass("dim-label");
        fallbackBin.SetChild(fallbackLabel);
        stack.AddNamed(fallbackBin, MediaStackState.Fallback);

        clamp.SetChild(stack);
        CommentGifSlot.SetChild(clamp);

        _gifControls = new GifControls(stack, sizer, picture);
        return _gifControls;
    }

    private EditControls EnsureEditControls()
    {
        if (_editControls is not null)
            return _editControls;

        var box = Box.New(Orientation.Vertical, 8);

        var scroller = ScrolledWindow.New();
        scroller.SetHexpand(true);
        scroller.SetPolicy(PolicyType.Never, PolicyType.Automatic);
        scroller.SetPropagateNaturalHeight(true);
        scroller.SetMinContentHeight(54);
        scroller.SetMaxContentHeight(140);

        var textView = TextView.New();
        textView.SetWrapMode(WrapMode.Word);
        textView.SetAcceptsTab(false);
        textView.SetHexpand(true);
        textView.AddCssClass("comment-composer-text");
        scroller.SetChild(textView);

        var errorLabel = Label.New(string.Empty);
        errorLabel.SetVisible(false);
        errorLabel.SetWrap(true);
        errorLabel.SetXalign(0);
        errorLabel.AddCssClass("caption");
        errorLabel.AddCssClass("error");

        var actionsBox = Box.New(Orientation.Horizontal, 8);
        actionsBox.SetHalign(Align.End);

        var cancelButton = Button.NewWithLabel("Cancel");
        cancelButton.AddCssClass("comment-composer-button");
        SignalHandler<Button> onCancel = (_, _) => OnEditCancelClicked();
        cancelButton.OnClicked += onCancel;

        var saveButton = Button.New();
        saveButton.AddCssClass("suggested-action");
        saveButton.AddCssClass("comment-composer-button");
        SignalHandler<Button> onSave = (_, _) => OnEditSaveClicked();
        saveButton.OnClicked += onSave;

        var saveStack = Stack.New();
        saveStack.SetHhomogeneous(true);
        saveStack.SetVhomogeneous(true);
        saveStack.AddNamed(Label.New("Save"), "idle");
        var saveSpinner = Adw.Spinner.New();
        saveSpinner.SetSizeRequest(14, 14);
        saveSpinner.SetHalign(Align.Center);
        saveSpinner.SetValign(Align.Center);
        saveStack.AddNamed(saveSpinner, "loading");
        saveButton.SetChild(saveStack);

        actionsBox.Append(cancelButton);
        actionsBox.Append(saveButton);

        box.Append(scroller);
        box.Append(errorLabel);
        box.Append(actionsBox);
        CommentEditSlot.SetChild(box);

        if (textView.Buffer is { } editBuffer)
        {
            SignalHandler<TextBuffer> onEditChanged = OnEditBufferChanged;
            editBuffer.OnChanged += onEditChanged;
            Lifetime.OnRetire(() => editBuffer.OnChanged -= onEditChanged);
        }

        var editKeyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onEditKey =
            static (_, args) => args.Keyval == Gdk.Constants.KEY_Escape;
        editKeyController.OnKeyPressed += onEditKey;
        textView.AddController(editKeyController);

        Lifetime.OnRetire(() =>
        {
            editKeyController.OnKeyPressed -= onEditKey;
            textView.RemoveController(editKeyController);
            cancelButton.OnClicked -= onCancel;
            saveButton.OnClicked -= onSave;
        });

        _editControls = new EditControls(textView, errorLabel, cancelButton, saveButton, saveStack);
        return _editControls;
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
        promptLabel.AddCssClass("dim-label");

        var cancelButton = Button.NewWithLabel("Cancel");
        cancelButton.AddCssClass("comment-composer-button");
        SignalHandler<Button> onCancel = (_, _) => OnDeleteCancelClicked();
        cancelButton.OnClicked += onCancel;

        var confirmButton = Button.New();
        confirmButton.AddCssClass("destructive-action");
        confirmButton.AddCssClass("comment-composer-button");
        SignalHandler<Button> onConfirm = (_, _) => OnDeleteConfirmClicked();
        confirmButton.OnClicked += onConfirm;

        var confirmStack = Stack.New();
        confirmStack.SetHhomogeneous(true);
        confirmStack.SetVhomogeneous(true);
        confirmStack.AddNamed(Label.New("Delete"), "idle");
        var spinner = Adw.Spinner.New();
        spinner.SetSizeRequest(14, 14);
        spinner.SetHalign(Align.Center);
        spinner.SetValign(Align.Center);
        confirmStack.AddNamed(spinner, "loading");
        confirmButton.SetChild(confirmStack);

        box.Append(promptLabel);
        box.Append(cancelButton);
        box.Append(confirmButton);
        CommentDeleteConfirmSlot.SetChild(box);

        Lifetime.OnRetire(() =>
        {
            cancelButton.OnClicked -= onCancel;
            confirmButton.OnClicked -= onConfirm;
        });

        _deleteConfirmControls = new DeleteConfirmControls(cancelButton, confirmButton, confirmStack);
        return _deleteConfirmControls;
    }

    private ReplyControls EnsureReplyControls()
    {
        if (_replyControls is not null)
            return _replyControls;

        var replyBox = Box.New(Orientation.Vertical, 8);
        replyBox.AddCssClass("comment-reply-box");

        var inputRow = Box.New(Orientation.Horizontal, 10);
        inputRow.SetHexpand(true);

        var avatarStack = Stack.New();
        avatarStack.SetSizeRequest(24, 24);
        avatarStack.SetHalign(Align.Start);
        avatarStack.SetValign(Align.Start);
        avatarStack.SetHexpand(false);
        avatarStack.SetVexpand(false);
        avatarStack.SetOverflow(Overflow.Hidden);
        avatarStack.SetTransitionType(StackTransitionType.Crossfade);
        avatarStack.SetTransitionDuration(150);
        avatarStack.AccessibleRole = AccessibleRole.Presentation;
        avatarStack.AddCssClass("media-avatar-stack");

        var avatarLoading = Bin.New();
        avatarLoading.AddCssClass("media-skeleton");
        avatarLoading.AddCssClass("media-skeleton-circle");
        avatarStack.AddNamed(avatarLoading, MediaStackState.Loading);

        var avatarPicture = Avatar.New(24, null, false);
        avatarPicture.AccessibleRole = AccessibleRole.Presentation;
        avatarStack.AddNamed(avatarPicture, MediaStackState.Picture);

        var avatarFallback = Image.NewFromIconName("avatar-default-symbolic");
        avatarFallback.SetPixelSize(14);
        avatarFallback.SetHalign(Align.Center);
        avatarFallback.SetValign(Align.Center);
        avatarFallback.AccessibleRole = AccessibleRole.Presentation;
        avatarFallback.AddCssClass("media-fallback-icon");
        avatarStack.AddNamed(avatarFallback, MediaStackState.Fallback);

        var textOverlay = Overlay.New();
        textOverlay.SetHexpand(true);

        var scroller = ScrolledWindow.New();
        scroller.SetHexpand(true);
        scroller.SetPolicy(PolicyType.Never, PolicyType.Automatic);
        scroller.SetPropagateNaturalHeight(true);
        scroller.SetMinContentHeight(44);
        scroller.SetMaxContentHeight(120);

        var textView = TextView.New();
        textView.SetWrapMode(WrapMode.Word);
        textView.SetAcceptsTab(false);
        textView.SetHexpand(true);
        textView.AddCssClass("comment-composer-text");
        scroller.SetChild(textView);
        textOverlay.SetChild(scroller);

        var placeholder = Label.New("Add a reply…");
        placeholder.SetHalign(Align.Start);
        placeholder.SetValign(Align.Start);
        placeholder.SetCanTarget(false);
        placeholder.AddCssClass("dim-label");
        textOverlay.AddOverlay(placeholder);

        inputRow.Append(avatarStack);
        inputRow.Append(textOverlay);

        var errorLabel = Label.New(string.Empty);
        errorLabel.SetVisible(false);
        errorLabel.SetWrap(true);
        errorLabel.SetXalign(0);
        errorLabel.AddCssClass("caption");
        errorLabel.AddCssClass("error");

        var actionsBox = Box.New(Orientation.Horizontal, 8);
        actionsBox.SetHalign(Align.End);

        var cancelButton = Button.NewWithLabel("Cancel");
        cancelButton.AddCssClass("comment-composer-button");
        SignalHandler<Button> onCancel = (_, _) => OnReplyCancelClicked();
        cancelButton.OnClicked += onCancel;

        var submitButton = Button.New();
        submitButton.SetSensitive(false);
        submitButton.AddCssClass("suggested-action");
        submitButton.AddCssClass("comment-composer-button");
        SignalHandler<Button> onSubmit = (_, _) => OnReplySubmitClicked();
        submitButton.OnClicked += onSubmit;

        var submitStack = Stack.New();
        submitStack.SetHhomogeneous(true);
        submitStack.SetVhomogeneous(true);
        submitStack.AddNamed(Label.New("Reply"), "idle");
        var submitSpinner = Adw.Spinner.New();
        submitSpinner.SetSizeRequest(14, 14);
        submitSpinner.SetHalign(Align.Center);
        submitSpinner.SetValign(Align.Center);
        submitStack.AddNamed(submitSpinner, "loading");
        submitButton.SetChild(submitStack);

        actionsBox.Append(cancelButton);
        actionsBox.Append(submitButton);

        replyBox.Append(inputRow);
        replyBox.Append(errorLabel);
        replyBox.Append(actionsBox);
        CommentReplyRevealer.SetChild(replyBox);

        if (textView.Buffer is { } replyBuffer)
        {
            SignalHandler<TextBuffer> onReplyChanged = OnReplyBufferChanged;
            replyBuffer.OnChanged += onReplyChanged;
            Lifetime.OnRetire(() => replyBuffer.OnChanged -= onReplyChanged);
        }

        var replyKeyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onReplyKey =
            static (_, args) => args.Keyval == Gdk.Constants.KEY_Escape;
        replyKeyController.OnKeyPressed += onReplyKey;
        textView.AddController(replyKeyController);

        Lifetime.OnRetire(() =>
        {
            replyKeyController.OnKeyPressed -= onReplyKey;
            textView.RemoveController(replyKeyController);
            cancelButton.OnClicked -= onCancel;
            submitButton.OnClicked -= onSubmit;
        });

        _replyControls = new ReplyControls(
            avatarStack,
            avatarPicture,
            textView,
            placeholder,
            errorLabel,
            cancelButton,
            submitButton,
            submitStack);
        return _replyControls;
    }

    private sealed record MoreMenuControls(
        MenuButton MoreButton,
        Popover Popover,
        Button EditButton,
        Button DeleteButton);

    private sealed record GifControls(
        Stack Stack,
        Bin Sizer,
        Picture Picture);

    private sealed record EditControls(
        TextView TextView,
        Label ErrorLabel,
        Button CancelButton,
        Button SaveButton,
        Stack SaveStack);

    private sealed record DeleteConfirmControls(
        Button CancelButton,
        Button ConfirmButton,
        Stack ConfirmStack);

    private sealed record ReplyControls(
        Stack AvatarStack,
        Avatar AvatarPicture,
        TextView TextView,
        Label PlaceholderLabel,
        Label ErrorLabel,
        Button CancelButton,
        Button SubmitButton,
        Stack SubmitStack);
}