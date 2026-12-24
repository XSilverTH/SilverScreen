using System.Collections.Concurrent;
using System.ComponentModel;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Account.Profile;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Player.RichText;

namespace SilverScreen.Player.Comments;

/// <summary>
///     Feature-scoped presentation helpers shared between <see cref="CommentsView" /> and its recycled
///     <see cref="CommentRowView" /> rows.
/// </summary>
public sealed class CommentsRowContext : INotifyPropertyChanged
{
    private readonly HashSet<CommentRowView> _activeRows = [];
    private readonly ConcurrentDictionary<string, (string Text, string Markup)> _markupCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingEnterIds = new(StringComparer.Ordinal);
    internal double? CachedLineHeight { get; set; }

    public Action? ScheduleStickyCollapseUpdate { get; set; }

    public Texture? ComposerAvatarTexture
    {
        get;
        internal set
        {
            if (ReferenceEquals(field, value))
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ComposerAvatarTexture)));
        }
    }

    public string? HoveredCollapseTargetId
    {
        get;
        internal set
        {
            if (string.Equals(field, value, StringComparison.Ordinal))
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HoveredCollapseTargetId)));
        }
    }

    internal IEnumerable<CommentRowView> ActiveRows => _activeRows;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RegisterRow(CommentRowView row)
    {
        _activeRows.Add(row);
    }

    internal void UnregisterRow(CommentRowView row)
    {
        _activeRows.Remove(row);
    }

    internal string GetOrBuildMarkup(string commentId, string text)
    {
        if (_markupCache.TryGetValue(commentId, out var cached) &&
            string.Equals(cached.Text, text, StringComparison.Ordinal))
            return cached.Markup;

        var markup = RichLabelMarkup.Build(text);
        _markupCache[commentId] = (text, markup);
        return markup;
    }

    internal void PrebuildMarkup(IReadOnlyList<CommentRowState> rows)
    {
        foreach (var row in rows)
        {
            var text = row.IsTranslated && !string.IsNullOrEmpty(row.TranslatedText)
                ? row.TranslatedText
                : row.Comment.Text;
            _ = GetOrBuildMarkup(row.Comment.Id, text);
        }
    }

    internal void MarkPendingEnter(string commentId)
    {
        _pendingEnterIds.Add(commentId);
    }

    internal bool ConsumePendingEnter(string commentId)
    {
        return _pendingEnterIds.Remove(commentId);
    }

    internal void ClearPendingEnters()
    {
        _pendingEnterIds.Clear();
    }

    internal void ClearMarkupCache()
    {
        _markupCache.Clear();
        _pendingEnterIds.Clear();
    }
}

[View(Composable = true)]
public sealed partial class CommentsView(
    CommentsViewModel viewModel,
    CommentsRowContext rowContext,
    PlayerViewModel? playerViewModel = null,
    IThumbnailService? thumbnails = null,
    AccountViewModel? account = null)
    : View<Box>, IFeatureScope
{
    private static readonly ILogger Logger = Log.ForContext<CommentsView>();

    private CollectionModel<CommentRowState, string>? _commentsModel;
    private bool _isSidebarVisible;
    private IReadOnlyList<CommentRowState>? _lastVisibleComments;
    private bool _pendingStickyCollapseUpdate;
    private CommentsViewState _state = new(CommentsViewStatus.Unavailable, [], string.Empty);
    private string? _stickyCollapseCommentId;

    public event EventHandler? CloseRequested;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<CommentsRowContext>();
    }

    public void SetSidebarVisible(bool visible)
    {
        if (IsRetired || _isSidebarVisible == visible)
            return;

        _isSidebarVisible = visible;
        if (visible)
        {
            viewModel.EnsureLoaded();
            SyncVisibleRows();
        }
    }

    protected override void OnInitialized()
    {
        rowContext.ScheduleStickyCollapseUpdate = ScheduleStickyCollapseUpdate;

        if (CommentsScrolledWindow.Vadjustment is { } vadj)
        {
            SignalHandler<Adjustment> onScroll = OnScrollValueChanged;
            vadj.OnValueChanged += onScroll;
            Lifetime.OnRetire(() => vadj.OnValueChanged -= onScroll);
        }

        _commentsModel = new CollectionModel<CommentRowState, string>(Lifetime, static row => row.Comment.Id);
        ViewBindings.BindItems(CommentsList)
            .ItemsSource(_commentsModel)
            .Selection(ItemSelectionMode.None)
            .Template<CommentRowView>()
            .Connect();

        CommentsStack.VisibleChildName = "unavailable";

        if (CommentsComposerText.Buffer is { } composerBuffer)
        {
            SignalHandler<TextBuffer> onBufferChanged = OnComposerBufferChanged;
            composerBuffer.OnChanged += onBufferChanged;
            Lifetime.OnRetire(() => composerBuffer.OnChanged -= onBufferChanged);
        }

        var composerKeyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onComposerKey =
            static (_, args) => args.Keyval == Gdk.Constants.KEY_Escape;
        composerKeyController.OnKeyPressed += onComposerKey;
        CommentsComposerText.AddController(composerKeyController);
        Lifetime.OnRetire(() =>
        {
            composerKeyController.OnKeyPressed -= onComposerKey;
            CommentsComposerText.RemoveController(composerKeyController);
        });

        if (account is not null)
        {
            var accountBindings = ViewBindings.For(account);
            accountBindings.Observe(static a => a.HasManualSession, _ => UpdateComposerAvailability());

            accountBindings.Bind(CommentsComposerAvatarPicture, static a => a.CustomImage)
                .FromAsync(static a => a.ProfileStatus == AccountProfilePresentationStatus.Ready ? a.AvatarUrl : null,
                    LoadComposerAvatarAsync)
                .LatestWins()
                .Owned()
                .PendingValue(null)
                .OnStateChanged(state =>
                {
                    if (IsRetired)
                        return;

                    var texture = CommentsComposerAvatarPicture.CustomImage as Texture;
                    rowContext.ComposerAvatarTexture = texture;
                    MediaStackState.Apply(CommentsComposerAvatarStack, state, texture is not null);
                });

            UpdateComposerAvailability();
        }

        Lifetime.OnRetire(() =>
        {
            rowContext.ComposerAvatarTexture = null;
            rowContext.ClearMarkupCache();
        });

        ViewBindings.Observe(viewModel, static vm => vm.State, Render);

        if (playerViewModel is not null)
        {
            _isSidebarVisible = playerViewModel.IsCommentsOpen;
            var playerBindings = ViewBindings.For(playerViewModel);
            playerBindings.Observe(static vm => vm.CurrentVideo, video =>
            {
                viewModel.SetVideo(video?.Id);
                if (video is not null && playerViewModel.IsCommentsOpen)
                    viewModel.EnsureLoaded();
            });
            playerBindings.Observe(static vm => vm.IsCommentsOpen, open =>
            {
                _isSidebarVisible = open;
                if (open)
                {
                    viewModel.EnsureLoaded();
                    SyncVisibleRows();
                }
            });
        }
        else
        {
            _isSidebarVisible = false;
        }
    }

    private void OnCloseButtonClicked()
    {
        playerViewModel?.SetCommentsOpen(false);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnRetryButtonClicked()
    {
        viewModel.Retry();
    }

    private void OnPaginationRetryClicked()
    {
        viewModel.LoadMoreAsync().FireAndForget(Logger);
    }

    private void OnScrollValueChanged(Adjustment sender, EventArgs args)
    {
        if (IsRetired || !_isSidebarVisible)
            return;

        rowContext.ClearPendingEnters();
        ScheduleStickyCollapseUpdate();

        var prefetchDistance = Math.Max(700.0, sender.PageSize);
        if (!_state.HasMore || _state.IsLoadingMore ||
            sender.Value + sender.PageSize < sender.Upper - prefetchDistance)
            return;

        viewModel.LoadMoreAsync().FireAndForget(Logger);
    }

    private void OnStickyCollapseButtonClicked()
    {
        if (!string.IsNullOrEmpty(_stickyCollapseCommentId))
            viewModel.ToggleCommentTextExpanded(_stickyCollapseCommentId);
    }

    private void ScheduleStickyCollapseUpdate()
    {
        if (_pendingStickyCollapseUpdate || IsRetired)
            return;

        _pendingStickyCollapseUpdate = true;
        ViewAsync.Idle(() =>
        {
            _pendingStickyCollapseUpdate = false;
            if (!IsRetired)
                UpdateStickyCollapsePill();
        });
    }

    private void UpdateStickyCollapsePill()
    {
        var viewportHeight = (double)CommentsScrolledWindow.GetAllocatedHeight();
        string? nextTargetId = null;

        if (viewportHeight > 0 && _state.Status == CommentsViewStatus.List)
            foreach (var row in rowContext.ActiveRows)
            {
                if (!row.IsLongAndExpanded || row.BoundCommentId is null)
                    continue;

                if (!row.TryGetBodyBoundsInViewport(CommentsScrolledWindow, out var bodyTop, out var bodyHeight))
                    continue;

                var bodyBottom = bodyTop + bodyHeight;
                var visibleTop = Math.Max(0.0, bodyTop);
                var visibleBottom = Math.Min(viewportHeight, bodyBottom);
                var visibleHeight = visibleBottom - visibleTop;

                if (!(bodyBottom > viewportHeight + 8.0) || !(visibleHeight >= 48.0)) continue;
                nextTargetId = row.BoundCommentId;
                break;
            }

        _stickyCollapseCommentId = nextTargetId;
        var shouldShow = nextTargetId is not null;
        CommentsStickyCollapseRevealer.SetCanTarget(shouldShow);
        CommentsStickyCollapseRevealer.SetRevealChild(shouldShow);
        if (shouldShow)
            CommentsStickyCollapseRevealer.AddCssClass("revealed");
        else
            CommentsStickyCollapseRevealer.RemoveCssClass("revealed");
    }

    private void OnSortDropdownSelected()
    {
        viewModel.SetSortSelection(CommentsSortDropdown.GetSelected());
    }

    private void OnComposeButtonClicked()
    {
        if (account is not null && !account.HasManualSession)
            return;

        var reveal = !CommentsComposerRevealer.RevealChild;
        CommentsComposerRevealer.RevealChild = reveal;
        if (reveal)
            CommentsComposerText.GrabFocus();
        else
            viewModel.ClearPostError();
    }

    private async Task OnComposerSubmitClicked()
    {
        if (IsRetired || CommentsComposerText.Buffer is not { } buffer)
            return;

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        if (string.IsNullOrWhiteSpace(text))
            return;

        var posted = await viewModel
            .PostCommentAsync(text, account?.DisplayName, account?.AvatarUrl)
            .ConfigureAwait(false);
        if (!posted || IsRetired)
            return;

        ViewAsync.Post(() =>
        {
            if (IsRetired) return;
            CommentsComposerText.Buffer?.SetText(string.Empty, 0);
            CommentsComposerRevealer.RevealChild = false;
        });
    }

    private void UpdateComposerAvailability()
    {
        if (IsRetired || account is null)
            return;

        var canCompose = account.HasManualSession;
        CommentsComposeButton.Sensitive = canCompose;
        CommentsComposeButton.TooltipText = canCompose
            ? "Add a comment"
            : "Sign in to YouTube to add a comment";
        if (!canCompose)
            CommentsComposerRevealer.RevealChild = false;
    }

    private async Task<Paintable?> LoadComposerAvatarAsync(string? avatarUrl, CancellationToken ct)
    {
        if (thumbnails is null || string.IsNullOrWhiteSpace(avatarUrl))
            return null;

        try
        {
            var thumbnail = await thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (thumbnail is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(thumbnail.LocalPath, 32, 32, ct)
                .ConfigureAwait(false);
            return pixbuf is not null ? Texture.NewForPixbuf(pixbuf) : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            Logger.Debug(exception, "Failed to load composer avatar");
            return null;
        }
    }

    private void OnComposerBufferChanged(TextBuffer sender, EventArgs args)
    {
        if (!string.IsNullOrEmpty(_state.PostCommentError))
            viewModel.ClearPostError();

        UpdateComposerInputState();
    }

    private void UpdateComposerInputState()
    {
        var buffer = CommentsComposerText.Buffer;
        if (buffer is null)
            return;

        buffer.GetBounds(out var start, out var end);
        var text = buffer.GetText(start, end, false);
        CommentsComposerPlaceholder.Visible = string.IsNullOrEmpty(text);
        CommentsComposerSubmitButton.Sensitive = !_state.IsPostingComment && !string.IsNullOrWhiteSpace(text);
    }

    private void Render(CommentsViewState state)
    {
        _state = state;
        if (state.Status is CommentsViewStatus.Unavailable or CommentsViewStatus.Loading)
        {
            ClearMountedRows();
        }
        else if (_isSidebarVisible)
        {
            SyncVisibleRows();
        }
        else if (state.VisibleComments.Count == 0 && _lastVisibleComments is { Count: > 0 })
        {
            ClearMountedRows();
        }
        else if (state.Status == CommentsViewStatus.List && state.VisibleComments.Count > 0)
        {
            var snapshot = state.VisibleComments;
            _ = Task.Run(() => rowContext.PrebuildMarkup(snapshot));
        }

        CommentsComposerText.Sensitive = !state.IsPostingComment;
        CommentsComposerSubmitStack.VisibleChildName = state.IsPostingComment ? "loading" : "idle";
        UpdateComposerInputState();

        var hasPostError = !string.IsNullOrWhiteSpace(state.PostCommentError);
        CommentsComposerErrorLabel.Visible = hasPostError;
        CommentsComposerErrorLabel.SetText(state.PostCommentError ?? string.Empty);

        CommentsPaginationLoadingRevealer.RevealChild = state.IsLoadingMore;
        CommentsPaginationLoadingLabel.SetText(state.PaginationLoadingMessage);
        var showPaginationError = !string.IsNullOrWhiteSpace(state.PaginationError) && !state.IsLoadingMore;
        if (showPaginationError)
            CommentsPaginationErrorLabel.SetText(state.PaginationError!);
        CommentsPaginationErrorRevealer.RevealChild = showPaginationError;

        switch (state.Status)
        {
            case CommentsViewStatus.Unavailable:
                CommentsStack.VisibleChildName = "unavailable";
                break;
            case CommentsViewStatus.Loading:
                CommentsStack.VisibleChildName = "loading";
                break;
            case CommentsViewStatus.Error:
                CommentsErrorPage.Description = state.StatusMessage;
                CommentsStack.VisibleChildName = "error";
                break;
            case CommentsViewStatus.Empty:
                CommentsEmptyPage.Description = state.StatusMessage;
                CommentsStack.VisibleChildName = "empty";
                break;
            case CommentsViewStatus.List:
                CommentsStack.VisibleChildName = "list";
                break;
        }
    }

    private void SyncVisibleRows()
    {
        if (ReferenceEquals(_lastVisibleComments, _state.VisibleComments))
            return;

        var previous = _lastVisibleComments;
        var next = _state.VisibleComments;
        rowContext.ClearPendingEnters();

        if (previous is { Count: > 0 } && next.Count > 0)
        {
            var previousIds = new HashSet<string>(previous.Count, StringComparer.Ordinal);
            foreach (var row in previous)
                previousIds.Add(row.Comment.Id);

            foreach (var row in next)
            {
                if (row.Depth > 0 &&
                    !row.IsCollapsing &&
                    !previousIds.Contains(row.Comment.Id) &&
                    row.AncestorCommentIds is { Count: > 0 } ancestors &&
                    previousIds.Contains(ancestors[0]))
                    rowContext.MarkPendingEnter(row.Comment.Id);
            }
        }

        _lastVisibleComments = next;
        _commentsModel?.SetItems(next);
        ScheduleStickyCollapseUpdate();
    }

    private void ClearMountedRows()
    {
        if (_lastVisibleComments is not null)
        {
            _lastVisibleComments = null;
            _commentsModel?.SetItems([]);
        }

        rowContext.ClearMarkupCache();
        if (CommentsScrolledWindow.Vadjustment is { } vadj && vadj.Value != 0)
            vadj.Value = 0;
    }
}