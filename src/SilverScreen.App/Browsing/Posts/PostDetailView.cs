using Adw;
using Giral;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Preferences;
using SilverScreen.Player.Comments;
using SilverScreen.Player.RichText;
using SilverScreen.Shell.Navigation;

namespace SilverScreen.Browsing.Posts;

/// <summary>
///     Pushed navigation page for standalone YouTube post URLs and shared original posts,
///     pairing the post with a left-side interactive comments sidebar.
/// </summary>
[View]
public sealed partial class PostDetailView(
    PostNavigationArgs args,
    PostDetailViewModel viewModel,
    CommentsViewModel commentsViewModel,
    IShellRefreshCoordinator refreshCoordinator)
    : View<OverlaySplitView, PostDetailViewModel>(viewModel), IFeatureScope, INavigationParticipant
{
    private static readonly ILogger Logger = Log.ForContext<PostDetailView>();
    private bool _loaded;
    private bool _syncingSidebar;

    private bool IsLoading =>
        ViewModel.State.IsLoading || commentsViewModel.State.Status == CommentsViewStatus.Loading;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<PostDetailViewModel>();
        services.AddScoped<IPostInteractionHandler>(static sp => sp.GetRequiredService<PostDetailViewModel>());
        services.AddScoped<IYouTubeCommentService>(static sp =>
            sp.GetRequiredService<IPostService>().CreatePostCommentService());
        services.AddScoped<CommentsViewModel>(static sp => new CommentsViewModel(
            sp.GetRequiredService<IYouTubeCommentService>(),
            sp.GetService<IPreferencesService>(),
            sp.GetService<INotificationService>()));
        services.AddScoped<PlayerLinkRouter>(static sp =>
        {
            var vm = sp.GetRequiredService<PostDetailViewModel>();
            var nav = sp.GetRequiredService<INavigationService>();
            var playback = sp.GetRequiredService<IPlaybackModeRoutingService>();
            return new PlayerLinkRouter(
                static _ => { },
                video => playback.PlayAsync(new PlaybackRequest([video])).FireAndForget(Logger),
                (url, name) => nav.NavigateToChannel(url, name),
                tag => nav.NavigateToSearch("#" + tag),
                vm.OpenExternalLink,
                postId => nav.NavigateToPost(postId));
        });
    }

    public object SaveState()
    {
        return new PostDetailPageState(
            ViewModel.State.PostCard?.Post,
            PostDetailScrolledWindow.Vadjustment?.Value ?? 0);
    }

    public void RestoreState(object? state)
    {
        if (state is not PostDetailPageState saved)
            return;

        if (saved.Post is not null)
        {
            _loaded = true;
            ViewModel.LoadAsync(args.PostId, saved.Post).FireAndForget(Logger);
            commentsViewModel.SetPost(args.PostId);
        }

        if (saved.ScrollValue > 0)
            ViewAsync.Idle(() =>
            {
                if (IsRetired || PostDetailScrolledWindow.Vadjustment is not { } vadj)
                    return;
                var max = Math.Max(0, vadj.Upper - vadj.PageSize);
                vadj.Value = Math.Clamp(saved.ScrollValue, 0, max);
            });
    }

    protected override void OnViewModelBound()
    {
        Bind(PostCardHost).From(static vm => vm.PostCard);
        Observe(static vm => vm.State, Render);
    }

    protected override void OnInitialized()
    {
        ViewModel.OpenExternalLinkRequested = OpenExternalLink;
        commentsViewModel.StateChanged += OnCommentsStateChanged;

        if (PostCommentsHost.MountedView is CommentsView commentsView)
        {
            commentsView.SetSidebarVisible(Root.ShowSidebar);
            commentsView.CloseRequested += OnCommentsCloseRequested;
            Lifetime.OnRetire(() => commentsView.CloseRequested -= OnCommentsCloseRequested);
        }

        Lifetime.OnRetire(() =>
        {
            ViewModel.OpenExternalLinkRequested = null;
            commentsViewModel.StateChanged -= OnCommentsStateChanged;
        });
    }

    protected override void OnActivated()
    {
        if (ActivationLifetime is { } active)
        {
            var reg = refreshCoordinator.RegisterActivePage(RefreshAsync, () => IsLoading);
            active.OnRetire(reg.Dispose);
        }

        if (_loaded || string.IsNullOrWhiteSpace(args.PostId))
            return;

        _loaded = true;
        ViewModel.LoadAsync(args.PostId, args.InitialPost).FireAndForget(Logger);
        commentsViewModel.SetPost(args.PostId);
    }

    private void Render(PostDetailViewState state)
    {
        if (IsRetired)
            return;

        if (state.PostCard is not null)
        {
            PostDetailStack.VisibleChildName = "content";
        }
        else if (state.IsLoading)
        {
            PostDetailStack.VisibleChildName = "loading";
        }
        else
        {
            PostDetailErrorPage.Description = state.ErrorMessage
                                              ?? "YouTube couldn’t load this post. Try again in a moment.";
            PostDetailStack.VisibleChildName = "error";
        }

        var showSidebar = state.PostCard is not null && state.IsCommentsOpen;
        if (PostCommentsHost.MountedView is CommentsView commentsView)
            commentsView.SetSidebarVisible(showSidebar);

        if (Root.ShowSidebar != showSidebar)
        {
            _syncingSidebar = true;
            try
            {
                Root.ShowSidebar = showSidebar;
            }
            finally
            {
                _syncingSidebar = false;
            }
        }

        refreshCoordinator.NotifyLoadingChanged();
    }

    private void OnCommentsSidebarToggled()
    {
        if (IsRetired || _syncingSidebar)
            return;

        var open = Root.ShowSidebar;
        if (PostCommentsHost.MountedView is CommentsView commentsView)
            commentsView.SetSidebarVisible(open);

        ViewModel.SetCommentsOpen(open);
    }

    private void OnCommentsCloseRequested(object? sender, EventArgs e)
    {
        ViewModel.SetCommentsOpen(false);
    }

    private void OpenExternalLink(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            Launcher.LaunchAsync(uri).FireAndForget(Logger);
    }

    private void OnCommentsStateChanged(object? sender, CommentsViewState state)
    {
        refreshCoordinator.NotifyLoadingChanged();
    }

    private async Task RefreshAsync()
    {
        commentsViewModel.Retry();
        await ViewModel.RefreshAsync().ConfigureAwait(false);
    }

    private void OnRetryClicked()
    {
        ViewModel.RefreshAsync().FireAndForget(Logger);
        commentsViewModel.Retry();
    }

    private sealed record PostDetailPageState(YouTubePost? Post, double ScrollValue);
}
