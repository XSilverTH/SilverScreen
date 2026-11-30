using Cairo;
using Gdk;
using GdkPixbuf;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Player.RichText;
using XSTH.Blueprint.Helpers;

namespace SilverScreen.Player.Comments;

public partial class CommentRowView : ViewBase<Box>
{
    private const int AvatarSize = 32;
    private const int FirstLevelIndent = 56;
    private const int IndentPerDepth = 24;
    private const int MaxVisualDepth = 4;
    private const double CollapsedVisibleLines = 5.75;
    private const double LongCommentThresholdLines = 6.5;
    private const uint ExpandAnimationDurationMs = 220;
    private static readonly ILogger Logger = Log.ForContext<CommentRowView>();

    private readonly NativeMemoryPressure _avatarPressure = new();
    private readonly Action<string>? _beginEditRequested;
    private readonly Action<string>? _beginReplyRequested;
    private readonly Action<string>? _cancelEditRequested;
    private readonly Action<string>? _cancelReplyRequested;
    private readonly Action<string>? _deleteRequested;
    private readonly Func<string, bool> _linkActivated;
    private readonly Action<string>? _likeRequested;
    private readonly Action<string>? _loadMoreRepliesRequested;
    private readonly Action<string> _repliesToggleRequested;
    private readonly Action<string, string>? _replyDraftChanged;
    private readonly Action<string, string>? _saveEditRequested;
    private readonly Action? _stickyCollapseChanged;
    private readonly Action<string, string>? _submitReplyRequested;
    private readonly Action<string>? _textExpandToggleRequested;
    private readonly IThumbnailService? _thumbnails;
    private readonly Action<string>? _translateRequested;

    private CancellationTokenSource? _avatarCancellation;
    private Texture? _avatarTexture;
    private Adw.TimedAnimation? _expandAnimation;
    private double _expandProgress;
    private int _fullTextHeight;
    private bool _isHovered;
    private bool _isLongComment;
    private string? _loadedAvatarUrl;
    private bool _pendingOverlaySync;

    private IReadOnlyList<bool> _boundAncestorHasMoreSiblings = [];
    private bool? _boundCanTranslate;
    private int _boundDepth;
    private bool? _boundHasMoreReplies;
    private bool _boundIsEditing;
    private bool _boundIsPostingReply;
    private bool _boundIsReplying;
    private bool _boundIsTextExpanded;
    private bool _suppressReplyBufferChanged;
    private bool _boundIsFirstSibling = true;
    private bool _boundIsLastInThread = true;
    private bool _boundIsLastSibling = true;
    private bool? _boundIsLoadingReplies;
    private bool? _boundIsTranslated;
    private bool? _boundIsTranslating;
    private string? _boundLoadMoreRepliesParentId;
    private bool? _boundRepliesVisible;
    private int _boundReplyCount = -1;
    private string? _boundText;
    private string? _boundThreadRootCommentId;
    private string? _boundTranslationError;

    public CommentRowView(
        Action<string> repliesToggleRequested,
        Func<string, bool> linkActivated,
        Action<string>? translateRequested = null,
        Action<string>? loadMoreRepliesRequested = null,
        IThumbnailService? thumbnails = null,
        Action<string>? likeRequested = null,
        Action<string>? beginEditRequested = null,
        Action<string>? cancelEditRequested = null,
        Action<string, string>? saveEditRequested = null,
        Action<string>? deleteRequested = null,
        Action<string>? textExpandToggleRequested = null,
        Action? stickyCollapseChanged = null,
        Action<string>? beginReplyRequested = null,
        Action<string>? cancelReplyRequested = null,
        Action<string, string>? replyDraftChanged = null,
        Action<string, string>? submitReplyRequested = null)
    {
        _repliesToggleRequested =
            repliesToggleRequested ?? throw new ArgumentNullException(nameof(repliesToggleRequested));
        _linkActivated = linkActivated ?? throw new ArgumentNullException(nameof(linkActivated));
        _translateRequested = translateRequested;
        _loadMoreRepliesRequested = loadMoreRepliesRequested;
        _thumbnails = thumbnails;
        _likeRequested = likeRequested;
        _beginEditRequested = beginEditRequested;
        _cancelEditRequested = cancelEditRequested;
        _saveEditRequested = saveEditRequested;
        _deleteRequested = deleteRequested;
        _textExpandToggleRequested = textExpandToggleRequested;
        _stickyCollapseChanged = stickyCollapseChanged;
        _beginReplyRequested = beginReplyRequested;
        _cancelReplyRequested = cancelReplyRequested;
        _replyDraftChanged = replyDraftChanged;
        _submitReplyRequested = submitReplyRequested;

        comment_tree_gutter.SetDrawFunc(DrawTreeLines);
        DisableInnerScrollCapture(comment_text_clip);
        var textVadj = comment_text_clip.Vadjustment;
        if (textVadj is not null)
            Lifetime.Track(
                () => textVadj.OnChanged += OnTextClipAdjustmentChanged,
                () => textVadj.OnChanged -= OnTextClipAdjustmentChanged);

        var cardMotion = EventControllerMotion.New();
        cardMotion.SetPropagationPhase(PropagationPhase.Capture);
        Lifetime.Attach(
            comment_card,
            cardMotion,
            c =>
            {
                c.OnEnter += OnCardMotionEnter;
                c.OnLeave += OnCardMotionLeave;
            },
            c =>
            {
                c.OnEnter -= OnCardMotionEnter;
                c.OnLeave -= OnCardMotionLeave;
            });

        var editBuffer = comment_edit_text.Buffer;
        if (editBuffer is not null)
            Lifetime.Track(
                () => editBuffer.OnChanged += OnEditBufferChanged,
                () => editBuffer.OnChanged -= OnEditBufferChanged);

        var replyBuffer = comment_reply_text.Buffer;
        if (replyBuffer is not null)
            Lifetime.Track(
                () => replyBuffer.OnChanged += OnReplyBufferChanged,
                () => replyBuffer.OnChanged -= OnReplyBufferChanged);
        Lifetime.Track(() => { }, () =>
        {
            CancelAvatarLoad();
            CancelExpandAnimation();
        });
    }

    internal string? BoundCommentId { get; private set; }

    private async Task LoadAvatarAsync(string avatarUrl)
    {
        if (string.Equals(_loadedAvatarUrl, avatarUrl, StringComparison.Ordinal))
            return;

        ClearAvatar();
        _loadedAvatarUrl = avatarUrl;
        if (_thumbnails is null)
            return;

        var cts = new CancellationTokenSource();
        _avatarCancellation = cts;
        var ct = cts.Token;

        Pixbuf? pixbuf = null;
        try
        {
            var thumbnail = await _thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (thumbnail is not null)
                pixbuf = await ImagePixbufLoader.DecodeAsync(thumbnail.LocalPath, AvatarSize, AvatarSize, ct)
                    .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                Logger.Warning(ex, "Failed comment avatar load");
            return;
        }

        if (pixbuf is null || IsDisposed || ct.IsCancellationRequested)
        {
            pixbuf?.Dispose();
            return;
        }

        var decoded = pixbuf;
        Lifetime.Idle(() =>
        {
            try
            {
                if (IsDisposed || ct.IsCancellationRequested)
                    return false;

                var texture = Texture.NewForPixbuf(decoded);
                comment_avatar.CustomImage = texture;
                _avatarTexture?.Dispose();
                _avatarTexture = texture;
                _avatarPressure.Track(AvatarSize * AvatarSize * 4);
            }
            finally
            {
                decoded.Dispose();
            }

            return false;
        });
    }

    private void ClearAvatar()
    {
        CancelAvatarLoad();
        _loadedAvatarUrl = null;
        comment_avatar.CustomImage = null!;
        _avatarTexture?.Dispose();
        _avatarTexture = null;
    }

    private void CancelAvatarLoad()
    {
        if (_avatarCancellation is { } cts)
        {
            _avatarCancellation = null;
            cts.Cancel();
            cts.Dispose();
        }
    }

    private bool OnCommentTextActivateLink(Label sender, Label.ActivateLinkSignalArgs args)
    {
        return _linkActivated(args.Uri);
    }

    private void OnRepliesButtonClicked(object? sender, EventArgs args)
    {
        var targetId = _boundDepth == 0 ? BoundCommentId : _boundThreadRootCommentId;
        if (targetId is not null)
            _repliesToggleRequested(targetId);
    }

    private void OnNestedRepliesButtonClicked(object? sender, EventArgs args)
    {
        if (BoundCommentId is { } commentId)
            _repliesToggleRequested(commentId);
    }

    private void OnLoadMoreRepliesButtonClicked(object? sender, EventArgs args)
    {
        if (_boundLoadMoreRepliesParentId is { } parentId)
            _loadMoreRepliesRequested?.Invoke(parentId);
    }

    private void OnTranslateButtonClicked(object? sender, EventArgs args)
    {
        if (BoundCommentId is { } commentId)
            _translateRequested?.Invoke(commentId);
    }

    public void Bind(YouTubeComment comment, int replyCount, bool repliesVisible)
    {
        Bind(comment, replyCount, repliesVisible, null);
    }

    internal void Bind(
        YouTubeComment comment,
        int replyCount,
        bool repliesVisible,
        string? prebuiltMarkup,
        bool canTranslate = false,
        bool isTranslated = false,
        bool isTranslating = false,
        string? translatedText = null,
        string? translationError = null,
        int depth = 0,
        bool isFirstSibling = true,
        bool isLastSibling = true,
        bool isLastInThread = true,
        string? threadRootCommentId = null,
        IReadOnlyList<bool>? ancestorHasMoreSiblings = null,
        bool hasMoreReplies = false,
        bool isLoadingReplies = false,
        string? loadMoreRepliesParentId = null,
        bool canEdit = false,
        bool canDelete = false,
        bool isEditing = false,
        bool isSavingEdit = false,
        string? editError = null,
        bool isDeleting = false,
        string? deleteError = null,
        bool isTextExpanded = false,
        bool canReply = false,
        bool isReplying = false,
        bool isPostingReply = false,
        string? replyDraft = null,
        string? replyError = null,
        string? replyAuthorName = null,
        Texture? replyAvatarTexture = null)
    {
        var displayText = isTranslated && !string.IsNullOrEmpty(translatedText)
            ? translatedText
            : comment.Text;
        var sameId = string.Equals(BoundCommentId, comment.Id, StringComparison.Ordinal);
        var sameText = string.Equals(_boundText, displayText, StringComparison.Ordinal);

        BoundCommentId = comment.Id;
        if (!sameId)
        {
            comment_author_label.SetText(comment.AuthorName);
            comment_avatar.Text = comment.AuthorName;
            comment_published_time_label.SetText(comment.PublishedTimeText);
            comment_published_time_label.SetVisible(!string.IsNullOrWhiteSpace(comment.PublishedTimeText));

            if (_thumbnails is not null && !string.IsNullOrWhiteSpace(comment.AuthorAvatarUrl))
                LoadAvatarAsync(comment.AuthorAvatarUrl).FireAndForget(Logger);
            else
                ClearAvatar();
        }

        UpdateLikeButton(comment);
        UpdateManagementControls(
            comment,
            sameId,
            canEdit,
            canDelete,
            isEditing,
            isSavingEdit,
            editError,
            isDeleting,
            deleteError);

        var previousIsLastInThread = _boundIsLastInThread;
        _boundDepth = Math.Max(0, depth);
        _boundIsFirstSibling = isFirstSibling;
        _boundIsLastSibling = isLastSibling;
        _boundIsLastInThread = isLastInThread;
        _boundThreadRootCommentId = threadRootCommentId;
        _boundAncestorHasMoreSiblings = ancestorHasMoreSiblings ?? [];

        var isTopLevel = _boundDepth == 0;

        var effectiveDepth = Math.Min(_boundDepth, MaxVisualDepth);
        comment_tree_gutter.SetVisible(effectiveDepth > 0);
        comment_content_box.SetMarginStart(effectiveDepth > 0 ? 0 : 12);
        comment_content_box.SetMarginTop(effectiveDepth > 0 ? 10 : 12);
        comment_content_box.SetMarginBottom(effectiveDepth > 0 ? 10 : 12);
        if (effectiveDepth > 0)
        {
            var gutterWidth = FirstLevelIndent + (effectiveDepth - 1) * IndentPerDepth;
            comment_tree_gutter.SetContentWidth(gutterWidth);
            comment_tree_gutter.QueueDraw();
        }

        UpdateCardShapeClasses(isTopLevel, isLastInThread);

        if (!sameId || !sameText)
        {
            _boundText = displayText;
            SetCommentText(displayText, prebuiltMarkup);
        }

        UpdateTextExpansionState(sameId, isTextExpanded);

        if (!sameId ||
            _boundCanTranslate != canTranslate ||
            _boundIsTranslated != isTranslated ||
            _boundIsTranslating != isTranslating ||
            !string.Equals(_boundTranslationError, translationError, StringComparison.Ordinal))
        {
            _boundCanTranslate = canTranslate;
            _boundIsTranslated = isTranslated;
            _boundIsTranslating = isTranslating;
            _boundTranslationError = translationError;

            comment_translate_button.SetVisible(canTranslate);
            comment_translate_button.SetSensitive(!isTranslating);
            if (isTranslated)
                comment_translate_button.AddCssClass("accent");
            else
                comment_translate_button.RemoveCssClass("accent");

            comment_translate_button.SetTooltipText(isTranslating
                ? "Translating…"
                : !string.IsNullOrWhiteSpace(translationError)
                    ? translationError
                    : isTranslated
                        ? "Show original"
                        : "Translate comment");
        }

        var showLoadMore = !string.IsNullOrEmpty(loadMoreRepliesParentId);
        if (!sameId || !string.Equals(_boundLoadMoreRepliesParentId, loadMoreRepliesParentId, StringComparison.Ordinal))
        {
            _boundLoadMoreRepliesParentId = loadMoreRepliesParentId;
            comment_load_more_replies_button.SetVisible(showLoadMore);
        }

        var showNestedToggle = !isTopLevel && (replyCount > 0 || hasMoreReplies);
        if (!sameId ||
            previousIsLastInThread != isLastInThread ||
            _boundReplyCount != replyCount ||
            _boundRepliesVisible != repliesVisible ||
            _boundHasMoreReplies != hasMoreReplies ||
            _boundIsLoadingReplies != isLoadingReplies)
        {
            _boundReplyCount = replyCount;
            _boundRepliesVisible = repliesVisible;
            _boundHasMoreReplies = hasMoreReplies;
            _boundIsLoadingReplies = isLoadingReplies;

            // Top-level footer bar: shown on collapsed top-level with replies,
            // or on the last row of an expanded thread.
            var showFooterBar = (isTopLevel && (replyCount > 0 || hasMoreReplies) && isLastInThread) ||
                                (!isTopLevel && isLastInThread);
            comment_replies_button.SetVisible(showFooterBar);
            comment_replies_button.SetSensitive(isTopLevel ? !isLoadingReplies : true);
            if (showFooterBar)
            {
                var isExpandedBar = !isTopLevel || repliesVisible;
                comment_replies_chevron.SetFromIconName(isExpandedBar
                    ? "pan-up-symbolic"
                    : "pan-down-symbolic");
                comment_replies_label.SetText(isTopLevel && isLoadingReplies
                    ? "Loading replies…"
                    : isExpandedBar
                        ? "Hide replies"
                        : replyCount > 0
                            ? $"Show {FormatReplyCount(replyCount)}"
                            : "Show replies");
            }
            else
            {
                comment_replies_label.SetText(string.Empty);
            }

            comment_thread_divider.SetVisible(isTopLevel && !isLastInThread);

            comment_nested_replies_button.SetVisible(showNestedToggle);
            comment_nested_replies_button.SetSensitive(!isLoadingReplies);
            if (showNestedToggle)
            {
                comment_nested_replies_chevron.SetFromIconName(repliesVisible
                    ? "pan-up-symbolic"
                    : "pan-down-symbolic");
                comment_nested_replies_label.SetText(isLoadingReplies
                    ? "Loading replies…"
                    : repliesVisible
                        ? "Hide replies"
                        : replyCount > 0
                            ? $"Show {FormatReplyCount(replyCount)}"
                            : "Show replies");
            }
            else
            {
                comment_nested_replies_label.SetText(string.Empty);
            }
        }

        comment_inline_actions_box.SetVisible(showNestedToggle || showLoadMore);
        UpdateReplyControls(
            sameId,
            canReply,
            isReplying,
            isPostingReply,
            replyDraft,
            replyError,
            replyAuthorName,
            replyAvatarTexture);
    }

    public void Unbind()
    {
        BoundCommentId = null;
        _boundText = null;
        _boundReplyCount = -1;
        _boundRepliesVisible = null;
        _boundHasMoreReplies = null;
        _boundIsLoadingReplies = null;
        _boundLoadMoreRepliesParentId = null;
        _boundThreadRootCommentId = null;
        _boundCanTranslate = null;
        _boundIsTranslated = null;
        _boundIsTranslating = null;
        _boundTranslationError = null;
        _boundDepth = 0;
        _boundIsEditing = false;
        _boundIsPostingReply = false;
        _boundIsReplying = false;
        _boundIsTextExpanded = false;
        _isHovered = false;
        _isLongComment = false;
        _fullTextHeight = 0;
        _expandProgress = 0.0;
        CancelExpandAnimation();
        comment_text_clip.SetPolicy(PolicyType.Never, PolicyType.Never);
        comment_text_clip.SetMaxContentHeight(-1);
        comment_text_clip.SetMinContentHeight(-1);
        comment_text_fade.SetVisible(false);
        comment_text_fade.SetOpacity(1.0);
        comment_expand_revealer.SetRevealChild(false);
        comment_expand_revealer.RemoveCssClass("revealed");
        comment_expand_revealer.SetCanTarget(false);
        comment_body_overlay.SetVisible(true);
        _boundIsFirstSibling = true;
        _boundIsLastSibling = true;
        _boundIsLastInThread = true;
        _boundAncestorHasMoreSiblings = [];
        comment_card.RemoveCssClass("comment-row-top");
        comment_card.RemoveCssClass("comment-row-middle");
        comment_card.RemoveCssClass("comment-row-bottom");
        comment_tree_gutter.SetVisible(false);
        comment_content_box.SetMarginStart(12);
        comment_content_box.SetMarginTop(12);
        comment_content_box.SetMarginBottom(12);
        comment_author_label.SetText(string.Empty);
        comment_published_time_label.SetText(string.Empty);
        comment_published_time_label.SetVisible(false);
        comment_text_label.SetText(string.Empty);
        comment_translate_button.SetVisible(false);
        comment_translate_button.SetSensitive(true);
        comment_translate_button.RemoveCssClass("accent");
        comment_header_likes_label.SetText(string.Empty);
        comment_like_icon.SetFromResource("/SilverScreen/Assets/like-symbolic.svg");
        comment_like_button.SetSensitive(true);
        comment_like_button.RemoveCssClass("accent");
        comment_like_button.SetTooltipText("Like comment");
        comment_thread_divider.SetVisible(false);
        comment_replies_button.SetVisible(false);
        comment_replies_button.SetSensitive(true);
        comment_replies_label.SetText(string.Empty);
        comment_nested_replies_button.SetVisible(false);
        comment_nested_replies_button.SetSensitive(true);
        comment_nested_replies_label.SetText(string.Empty);
        comment_load_more_replies_button.SetVisible(false);
        comment_inline_actions_box.SetVisible(false);
        comment_more_button.SetVisible(false);
        comment_more_button.SetSensitive(true);
        comment_edit_button.SetVisible(false);
        comment_delete_button.SetVisible(false);
        comment_edit_box.SetVisible(false);
        comment_text_label.SetVisible(true);
        comment_body_overlay.SetVisible(true);
        comment_edit_text.SetSensitive(true);
        comment_edit_text.Buffer?.SetText(string.Empty, 0);
        comment_edit_error_label.SetVisible(false);
        comment_edit_error_label.SetText(string.Empty);
        comment_edit_save_button.SetLabel("Save");
        comment_edit_save_button.SetSensitive(false);
        comment_edit_cancel_button.SetSensitive(true);
        comment_delete_confirm_box.SetVisible(false);
        comment_delete_confirm_button.SetLabel("Delete");
        comment_delete_confirm_button.SetSensitive(true);
        comment_delete_cancel_button.SetSensitive(true);
        comment_action_error_label.SetVisible(false);
        comment_action_error_label.SetText(string.Empty);
        comment_reply_button.SetVisible(false);
        comment_reply_button.SetSensitive(true);
        comment_reply_button.RemoveCssClass("accent");
        comment_reply_revealer.SetRevealChild(false);
        comment_reply_avatar.Text = string.Empty;
        comment_reply_avatar.ShowInitials = false;
        comment_reply_avatar.CustomImage = null!;
        _suppressReplyBufferChanged = true;
        try
        {
            comment_reply_text.Buffer?.SetText(string.Empty, 0);
        }
        finally
        {
            _suppressReplyBufferChanged = false;
        }
        comment_reply_text.SetSensitive(true);
        comment_reply_placeholder.SetVisible(true);
        comment_reply_error_label.SetVisible(false);
        comment_reply_error_label.SetText(string.Empty);
        comment_reply_cancel_button.SetSensitive(true);
        comment_reply_submit_button.SetLabel("Reply");
        comment_reply_submit_button.SetSensitive(false);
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
        var allowEdit = canEdit && _beginEditRequested is not null;
        var allowDelete = canDelete && _deleteRequested is not null;
        comment_edit_button.SetVisible(allowEdit);
        comment_delete_button.SetVisible(allowDelete);
        comment_more_button.SetVisible(allowEdit || allowDelete);
        comment_more_button.SetSensitive(!isEditing && !isDeleting);

        if (!sameId)
            comment_delete_confirm_box.SetVisible(false);

        if (isDeleting)
            comment_delete_confirm_box.SetVisible(true);

        comment_delete_confirm_button.SetLabel(isDeleting ? "Deleting…" : "Delete");
        comment_delete_confirm_button.SetSensitive(!isDeleting);
        comment_delete_cancel_button.SetSensitive(!isDeleting);

        var hasDeleteError = !string.IsNullOrWhiteSpace(deleteError);
        comment_action_error_label.SetVisible(hasDeleteError);
        comment_action_error_label.SetText(deleteError ?? string.Empty);

        var wasEditing = _boundIsEditing;
        _boundIsEditing = isEditing;

        comment_text_label.SetVisible(!isEditing);
        comment_body_overlay.SetVisible(!isEditing);
        comment_edit_box.SetVisible(isEditing);
        if (isEditing)
            UpdatePillVisibility();

        if (isEditing)
        {
            if (!sameId || !wasEditing)
            {
                comment_edit_text.Buffer?.SetText(comment.Text, -1);
                comment_edit_text.GrabFocus();
            }

            comment_edit_text.SetSensitive(!isSavingEdit);
            comment_edit_cancel_button.SetSensitive(!isSavingEdit);
            comment_edit_save_button.SetLabel(isSavingEdit ? "Saving…" : "Save");
            UpdateEditSaveSensitivity(isSavingEdit);

            var hasEditError = !string.IsNullOrWhiteSpace(editError);
            comment_edit_error_label.SetVisible(hasEditError);
            comment_edit_error_label.SetText(editError ?? string.Empty);
        }
        else
        {
            comment_edit_error_label.SetVisible(false);
            comment_edit_error_label.SetText(string.Empty);
        }
    }

    private void OnEditBufferChanged(object? sender, EventArgs args)
    {
        UpdateEditSaveSensitivity(!comment_edit_text.Sensitive);
    }

    private void UpdateEditSaveSensitivity(bool isSaving)
    {
        var buffer = comment_edit_text.Buffer;
        if (buffer is null)
        {
            comment_edit_save_button.SetSensitive(false);
            return;
        }

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        comment_edit_save_button.SetSensitive(!isSaving && !string.IsNullOrWhiteSpace(text));
    }

    private void OnEditButtonClicked(object? sender, EventArgs args)
    {
        comment_more_popover.Popdown();
        if (!string.IsNullOrEmpty(BoundCommentId))
            _beginEditRequested?.Invoke(BoundCommentId);
    }

    private void OnEditCancelClicked(object? sender, EventArgs args)
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            _cancelEditRequested?.Invoke(BoundCommentId);
    }

    private void OnEditSaveClicked(object? sender, EventArgs args)
    {
        if (string.IsNullOrEmpty(BoundCommentId))
            return;

        var buffer = comment_edit_text.Buffer;
        if (buffer is null)
            return;

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        if (!string.IsNullOrWhiteSpace(text))
            _saveEditRequested?.Invoke(BoundCommentId, text);
    }

    private void OnDeleteButtonClicked(object? sender, EventArgs args)
    {
        comment_more_popover.Popdown();
        comment_action_error_label.SetVisible(false);
        comment_delete_confirm_box.SetVisible(true);
    }

    private void OnDeleteCancelClicked(object? sender, EventArgs args)
    {
        comment_delete_confirm_box.SetVisible(false);
    }

    private void OnDeleteConfirmClicked(object? sender, EventArgs args)
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            _deleteRequested?.Invoke(BoundCommentId);
    }

    private void UpdateReplyControls(
        bool sameId,
        bool canReply,
        bool isReplying,
        bool isPostingReply,
        string? replyDraft,
        string? replyError,
        string? replyAuthorName,
        Texture? replyAvatarTexture)
    {
        var allowReply = canReply && _beginReplyRequested is not null;
        comment_reply_button.SetVisible(allowReply);
        comment_reply_button.SetSensitive(!isPostingReply);
        if (isReplying)
            comment_reply_button.AddCssClass("accent");
        else
            comment_reply_button.RemoveCssClass("accent");

        var wasReplying = _boundIsReplying;
        _boundIsReplying = isReplying;
        _boundIsPostingReply = isPostingReply;

        comment_reply_revealer.SetRevealChild(isReplying);
        if (!isReplying)
        {
            comment_reply_error_label.SetVisible(false);
            comment_reply_error_label.SetText(string.Empty);
            return;
        }

        var hasAuthor = !string.IsNullOrWhiteSpace(replyAuthorName);
        comment_reply_avatar.Text = hasAuthor ? replyAuthorName! : string.Empty;
        comment_reply_avatar.ShowInitials = hasAuthor;
        comment_reply_avatar.CustomImage = replyAvatarTexture!;

        if (!sameId || !wasReplying)
        {
            var initialText = replyDraft ?? string.Empty;
            var buffer = comment_reply_text.Buffer;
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

            comment_reply_text.GrabFocus();
        }

        comment_reply_text.SetSensitive(!isPostingReply);
        comment_reply_cancel_button.SetSensitive(!isPostingReply);
        comment_reply_submit_button.SetLabel(isPostingReply ? "Replying…" : "Reply");
        UpdateReplyInputState(isPostingReply);

        var hasReplyError = !string.IsNullOrWhiteSpace(replyError);
        comment_reply_error_label.SetVisible(hasReplyError);
        comment_reply_error_label.SetText(replyError ?? string.Empty);
    }

    private void OnReplyBufferChanged(object? sender, EventArgs args)
    {
        if (_suppressReplyBufferChanged)
            return;

        var text = UpdateReplyInputState(_boundIsPostingReply);
        if (!string.IsNullOrEmpty(BoundCommentId))
            _replyDraftChanged?.Invoke(BoundCommentId, text);
    }

    private string UpdateReplyInputState(bool isPosting)
    {
        var buffer = comment_reply_text.Buffer;
        if (buffer is null)
        {
            comment_reply_placeholder.SetVisible(true);
            comment_reply_submit_button.SetSensitive(false);
            return string.Empty;
        }

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        comment_reply_placeholder.SetVisible(string.IsNullOrEmpty(text));
        comment_reply_submit_button.SetSensitive(!isPosting && !string.IsNullOrWhiteSpace(text));
        return text;
    }

    private void OnReplyButtonClicked(object? sender, EventArgs args)
    {
        if (string.IsNullOrEmpty(BoundCommentId) || _boundIsPostingReply)
            return;

        if (_boundIsReplying)
            _cancelReplyRequested?.Invoke(BoundCommentId);
        else
            _beginReplyRequested?.Invoke(BoundCommentId);
    }

    private void OnReplyCancelClicked(object? sender, EventArgs args)
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            _cancelReplyRequested?.Invoke(BoundCommentId);
    }

    private void OnReplySubmitClicked(object? sender, EventArgs args)
    {
        if (string.IsNullOrEmpty(BoundCommentId))
            return;

        var buffer = comment_reply_text.Buffer;
        if (buffer is null)
            return;

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        if (!string.IsNullOrWhiteSpace(text))
            _submitReplyRequested?.Invoke(BoundCommentId, text);
    }

    private void UpdateLikeButton(YouTubeComment comment)
    {
        comment_header_likes_label.SetText(PresentationFormatting.FormatCount(comment.LikeCount));
        var canToggle = _likeRequested is not null &&
                        !string.IsNullOrWhiteSpace(comment.IsLiked ? comment.UnlikeAction : comment.LikeAction);
        comment_like_button.SetSensitive(canToggle);
        comment_like_button.SetTooltipText(comment.IsLiked ? "Unlike comment" : "Like comment");
        comment_like_icon.SetFromResource(comment.IsLiked
            ? "/SilverScreen/Assets/liked-symbolic.svg"
            : "/SilverScreen/Assets/like-symbolic.svg");

        if (comment.IsLiked)
            comment_like_button.AddCssClass("accent");
        else
            comment_like_button.RemoveCssClass("accent");
    }

    private void OnLikeButtonClicked(object? sender, EventArgs args)
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            _likeRequested?.Invoke(BoundCommentId);
    }

    private void UpdateCardShapeClasses(bool isTopLevel, bool isLastInThread)
    {
        comment_card.RemoveCssClass("comment-row-top");
        comment_card.RemoveCssClass("comment-row-middle");
        comment_card.RemoveCssClass("comment-row-bottom");

        if (isTopLevel && !isLastInThread)
            comment_card.AddCssClass("comment-row-top");
        else if (!isTopLevel && !isLastInThread)
            comment_card.AddCssClass("comment-row-middle");
        else if (!isTopLevel && isLastInThread)
            comment_card.AddCssClass("comment-row-bottom");
    }

    private void DrawTreeLines(DrawingArea area, Context cr, int width, int height)
    {
        var effectiveDepth = Math.Min(_boundDepth, MaxVisualDepth);
        if (width <= 0 || height <= 0 || effectiveDepth <= 0)
            return;

        double alpha;
        if (area.GetStyleContext().LookupColor("window_fg_color", out var fg))
        {
            cr.SetSourceRgb(fg.Red, fg.Green, fg.Blue);
            alpha = 0.22;
        }
        else
        {
            cr.SetSourceRgb(0.5, 0.5, 0.5);
            alpha = 0.35;
        }

        cr.PushGroup();
        cr.LineWidth = 1.5;
        cr.LineCap = LineCap.Round;
        cr.LineJoin = LineJoin.Round;

        var ancestorLimit = Math.Min(_boundAncestorHasMoreSiblings.Count, effectiveDepth - 1);
        for (var level = 0; level < ancestorLimit; level++)
        {
            if (!_boundAncestorHasMoreSiblings[level])
                continue;

            var ancestorX = level == 0
                ? 28.0
                : FirstLevelIndent + (level - 1) * IndentPerDepth + IndentPerDepth / 2.0;
            cr.MoveTo(ancestorX, 0);
            cr.LineTo(ancestorX, height);
            cr.Stroke();
        }

        var parentX = effectiveDepth == 1
            ? 28.0
            : FirstLevelIndent + (effectiveDepth - 2) * IndentPerDepth + IndentPerDepth / 2.0;
        var startY = effectiveDepth == 1 && _boundIsFirstSibling ? 8.0 : 0.0;
        var branchY = Math.Min(26.0, height / 2.0);
        var radius = Math.Min(10.0, Math.Max(4.0, width - parentX - 6.0));

        cr.MoveTo(parentX, startY);
        cr.LineTo(parentX, Math.Max(startY, branchY - radius));
        cr.ArcNegative(parentX + radius, branchY - radius, radius, Math.PI, Math.PI / 2.0);
        cr.LineTo(Math.Max(parentX + radius, width - 4.0), branchY);
        cr.Stroke();

        if (!_boundIsLastSibling)
        {
            cr.MoveTo(parentX, Math.Max(startY, branchY - radius));
            cr.LineTo(parentX, height);
            cr.Stroke();
        }

        cr.PopGroupToSource();
        cr.PaintWithAlpha(alpha);
    }

    private void OnExpandCollapseButtonClicked(object? sender, EventArgs args)
    {
        if (!string.IsNullOrEmpty(BoundCommentId))
            _textExpandToggleRequested?.Invoke(BoundCommentId);
    }

    private void OnCardMotionEnter(EventControllerMotion sender, EventArgs args)
    {
        if (IsDisposed || _isHovered)
            return;

        _isHovered = true;
        UpdatePillVisibility();
    }

    private void OnCardMotionLeave(EventControllerMotion sender, EventArgs args)
    {
        if (IsDisposed || !_isHovered)
            return;

        _isHovered = false;
        UpdatePillVisibility();
    }

    private static void DisableInnerScrollCapture(ScrolledWindow scrolledWindow)
    {
        var controllers = scrolledWindow.ObserveControllers();
        var count = controllers.GetNItems();
        for (uint i = 0; i < count; i++)
        {
            if (controllers.GetObject(i) is EventControllerScroll scrollController)
                scrollController.SetPropagationPhase(PropagationPhase.None);
        }
    }

    private void OnTextClipAdjustmentChanged(object? sender, EventArgs args)
    {
        if (IsDisposed)
            return;

        var vadj = comment_text_clip.Vadjustment;
        if (vadj is null)
            return;

        if (vadj.Value != 0)
            vadj.SetValue(0);

        var nextFullHeight = (int)Math.Ceiling(vadj.Upper);
        if (nextFullHeight != _fullTextHeight)
        {
            _fullTextHeight = nextFullHeight;
            ApplyClipHeight();
        }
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
            comment_text_clip.SetPolicy(PolicyType.Never, PolicyType.Never);
            comment_text_clip.SetMaxContentHeight(-1);
            comment_text_clip.SetMinContentHeight(-1);
            return;
        }

        var targetHeight = (int)Math.Round(collapsedHeight + (_fullTextHeight - collapsedHeight) * _expandProgress);
        targetHeight = Math.Clamp(targetHeight, collapsedHeight, _fullTextHeight);
        comment_text_clip.SetPolicy(PolicyType.Never, PolicyType.External);
        comment_text_clip.SetMaxContentHeight(-1);
        comment_text_clip.SetMinContentHeight(targetHeight);
        comment_text_clip.SetMaxContentHeight(targetHeight);
    }

    private double GetLineHeight()
    {
        var metrics = comment_text_label.GetPangoContext().GetMetrics(null, null);
        var height = metrics.GetHeight();
        if (height <= 0)
            height = metrics.GetAscent() + metrics.GetDescent();

        var lineHeight = height / (double)Pango.Constants.SCALE;
        return lineHeight > 1.0 ? lineHeight : 19.0;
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

        var animTarget = Adw.CallbackAnimationTarget.New(value =>
        {
            if (IsDisposed)
                return;

            _expandProgress = value;
            ApplyClipHeight();
            SyncFadeOpacity();
        });

        var animation = Adw.TimedAnimation.New(
            comment_text_clip,
            _expandProgress,
            target,
            ExpandAnimationDurationMs,
            animTarget);
        animation.SetEasing(Adw.Easing.EaseInOutCubic);
        animation.OnDone += (_, _) =>
        {
            if (IsDisposed)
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
        if (_pendingOverlaySync || IsDisposed)
            return;

        _pendingOverlaySync = true;
        Lifetime.Idle(() =>
        {
            _pendingOverlaySync = false;
            if (!IsDisposed)
                SyncOverlayState();
            return false;
        });
    }

    private void SyncOverlayState()
    {
        SyncFadeOpacity();

        comment_expand_icon.SetFromIconName(_boundIsTextExpanded ? "pan-up-symbolic" : "pan-down-symbolic");
        comment_expand_label.SetText(_boundIsTextExpanded ? "Collapse" : "Expand");
        comment_expand_button.SetTooltipText(_boundIsTextExpanded ? "Collapse comment" : "Expand comment");

        UpdatePillVisibility();
        _stickyCollapseChanged?.Invoke();
    }

    private void SyncFadeOpacity()
    {
        var showFade = _isLongComment && !_boundIsEditing && _expandProgress < 0.995;
        comment_text_fade.SetVisible(showFade);
        if (showFade)
            comment_text_fade.SetOpacity(Math.Clamp(1.0 - _expandProgress, 0.0, 1.0));
    }

    internal bool IsLongAndExpanded => _isLongComment && _boundIsTextExpanded && !_boundIsEditing;

    internal bool TryGetBodyBoundsInViewport(Widget viewport, out double top, out double height)
    {
        if (IsDisposed || !comment_card_overlay.ComputeBounds(viewport, out var bounds))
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

        comment_expand_revealer.SetCanTarget(shouldShow);
        comment_expand_revealer.SetRevealChild(shouldShow);
        if (shouldShow)
            comment_expand_revealer.AddCssClass("revealed");
        else
            comment_expand_revealer.RemoveCssClass("revealed");
    }

    private void SetCommentText(string text, string? prebuiltMarkup)
    {
        try
        {
            comment_text_label.SetMarkup(prebuiltMarkup ?? RichLabelMarkup.Build(text));
        }
        catch (Exception)
        {
            comment_text_label.SetText(text);
        }
    }

    private static string FormatReplyCount(int replyCount)
    {
        return replyCount == 1 ? "1 reply" : $"{replyCount:N0} replies";
    }
}
