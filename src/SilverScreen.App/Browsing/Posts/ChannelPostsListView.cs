using Adw;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.Posts;

[View(Composable = true)]
public sealed partial class ChannelPostsListView(ChannelPostsViewModel viewModel)
    : View<Bin>
{
    private static readonly ILogger Logger = Log.ForContext<ChannelPostsListView>();
    private CollectionModel<PostCardState, string>? _postsModel;
    private ChannelPostsViewState _state = ChannelPostsViewState.Empty;

    public ScrolledWindow ScrolledWindow => PostsScrolledWindow;
    public Adjustment? Vadjustment => PostsScrolledWindow.Vadjustment;
    public bool IsLoading => viewModel.IsBusy;

    public event EventHandler<bool>? RefreshLoadingChanged;

    protected override void OnInitialized()
    {
        _postsModel = new CollectionModel<PostCardState, string>(Lifetime, static item => item.Post.Id);
        ViewBindings.BindItems(PostsList)
            .ItemsSource(_postsModel)
            .Template<PostCardView>()
            .Connect();

        if (PostsScrolledWindow.Vadjustment is { } vadj)
        {
            SignalHandler<Adjustment> onScroll = OnScrollValueChanged;
            vadj.OnValueChanged += onScroll;
            Lifetime.OnRetire(() => vadj.OnValueChanged -= onScroll);
        }

        ViewBindings.Observe(viewModel, static vm => vm.State, Render);
    }

    public Task RefreshAsync()
    {
        return viewModel.RefreshAsync();
    }

    public void RestoreScrollValue(double value)
    {
        if (value <= 0)
            return;

        ViewAsync.Idle(() =>
        {
            if (IsRetired || PostsScrolledWindow.Vadjustment is not { } vadj)
                return;

            var max = Math.Max(0, vadj.Upper - vadj.PageSize);
            vadj.Value = Math.Clamp(value, 0, max);
        });
    }

    private void Render(ChannelPostsViewState state)
    {
        if (IsRetired)
            return;

        var wasLoading = _state.IsLoading || _state.IsLoadingMore;
        _state = state;

        _postsModel?.SetItems(state.Posts);

        PostsPaginationLoadingRevealer.RevealChild = state.IsLoadingMore;
        var showPaginationError = !string.IsNullOrWhiteSpace(state.PaginationError) && !state.IsLoadingMore;
        if (showPaginationError)
            PostsPaginationErrorLabel.SetText(state.PaginationError!);
        PostsPaginationErrorRevealer.RevealChild = showPaginationError;

        if (state is { IsLoading: true, Posts.Count: 0 })
        {
            PostsStack.VisibleChildName = "loading";
        }
        else if (state.Posts.Count > 0)
        {
            PostsStack.VisibleChildName = "content";
        }
        else
        {
            if (!state.IsSuccess)
            {
                PostsStatusPage.IconName = "network-error-symbolic";
                PostsStatusPage.Title = "Could not load posts";
                PostsStatusPage.Description =
                    state.StatusMessage ?? "YouTube couldn’t load channel posts. Try again in a moment.";
                PostsRetryButton.Visible = true;
            }
            else
            {
                PostsStatusPage.IconName = "chat-message-new-symbolic";
                PostsStatusPage.Title = "No posts yet";
                PostsStatusPage.Description =
                    state.StatusMessage ?? "This channel hasn’t published any community posts yet.";
                PostsRetryButton.Visible = false;
            }

            PostsStack.VisibleChildName = "status";
        }

        var isLoadingNow = state.IsLoading || state.IsLoadingMore;
        if (wasLoading != isLoadingNow)
            RefreshLoadingChanged?.Invoke(this, isLoadingNow);
    }

    private void OnScrollValueChanged(Adjustment sender, EventArgs args)
    {
        if (IsRetired || !_state.HasMore || _state.IsLoading || _state.IsLoadingMore)
            return;

        var prefetchDistance = Math.Max(700.0, sender.PageSize);
        if (sender.Value + sender.PageSize < sender.Upper - prefetchDistance)
            return;

        viewModel.LoadMoreAsync().FireAndForget(Logger);
    }

    private void OnRetryButtonClicked()
    {
        viewModel.RefreshAsync().FireAndForget(Logger);
    }

    private void OnPaginationRetryClicked()
    {
        viewModel.LoadMoreAsync().FireAndForget(Logger);
    }
}