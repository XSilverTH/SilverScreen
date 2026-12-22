using Adw;
using Giral;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Browsing.Posts;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Preferences;
using SilverScreen.Player.Comments;
using SilverScreen.Player.RichText;
using SilverScreen.Shell.Navigation;

namespace SilverScreen.Browsing.Channel;

/// <summary>
///     Pushed navigation destination displaying a channel header, video uploads, community posts,
///     and an in-place left comments sidebar for posts.
///     Provides feature-scoped view models and services to its declaratively composed child views
///     via <see cref="IFeatureScope" />.
/// </summary>
[View]
public sealed partial class ChannelView(
    ChannelNavigationArgs args,
    ChannelViewModel viewModel,
    ChannelPostsViewModel postsViewModel,
    CommentsViewModel commentsViewModel,
    IShellRefreshCoordinator refreshCoordinator)
    : View<OverlaySplitView>, IFeatureScope, INavigationParticipant
{
    private static readonly ILogger Logger = Log.ForContext<ChannelView>();
    private bool _loaded;
    private bool _syncingSidebar;

    private bool IsLoading => viewModel.State.ActiveSection == ChannelSection.Posts
        ? postsViewModel.IsBusy
        : (ChannelVideoListHost.MountedView as VideoListView)?.IsLoading ?? false;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<ChannelViewModel>();
        services.AddScoped<IVideoListSource>(static sp => sp.GetRequiredService<ChannelViewModel>());
        services.AddScoped<ChannelPostsViewModel>();
        services.AddScoped<IPostInteractionHandler>(static sp => sp.GetRequiredService<ChannelPostsViewModel>());
        services.AddScoped<IYouTubeCommentService>(static sp =>
            sp.GetRequiredService<IPostService>().CreatePostCommentService());
        services.AddScoped<CommentsViewModel>(static sp => new CommentsViewModel(
            sp.GetRequiredService<IYouTubeCommentService>(),
            sp.GetService<IPreferencesService>(),
            sp.GetService<INotificationService>()));
        services.AddScoped<PlayerLinkRouter>(static sp =>
        {
            var postsVm = sp.GetRequiredService<ChannelPostsViewModel>();
            var nav = sp.GetRequiredService<INavigationService>();
            var playback = sp.GetRequiredService<IPlaybackModeRoutingService>();
            return new PlayerLinkRouter(
                static _ => { },
                video => playback.PlayAsync(new PlaybackRequest([video])).FireAndForget(Logger),
                (url, name) => nav.NavigateToChannel(url, name),
                tag => nav.NavigateToSearch("#" + tag),
                postsVm.OpenExternalLink,
                postId => nav.NavigateToPost(postId));
        });
    }

    public object SaveState()
    {
        return new ChannelPageState(
            viewModel.CaptureNavigationState(),
            (ChannelVideoListHost.MountedView as VideoListView)?.Vadjustment?.Value ?? 0,
            postsViewModel.CaptureSnapshot(),
            (ChannelPostsListHost.MountedView as ChannelPostsListView)?.Vadjustment?.Value ?? 0);
    }

    public void RestoreState(object? state)
    {
        if (state is not ChannelPageState saved)
            return;

        _loaded = true;
        viewModel.RestoreNavigationState(saved.ViewModel);
        if (ChannelVideoListHost.MountedView is VideoListView videoList)
            videoList.RestoreScrollValue(saved.ScrollValue);

        if (saved.Posts is not null)
            postsViewModel.RestoreSnapshot(saved.Posts);
        if (ChannelPostsListHost.MountedView is ChannelPostsListView postsList)
            postsList.RestoreScrollValue(saved.PostsScrollValue);
    }

    protected override void OnInitialized()
    {
        postsViewModel.OpenExternalLinkRequested = OpenExternalLink;
        Lifetime.OnRetire(() => postsViewModel.OpenExternalLinkRequested = null);

        if (ChannelVideoListHost.MountedView is VideoListView videoList)
        {
            if (ChannelHeaderHost.MountedView is ChannelHeaderView header)
                header.AttachVideoList(videoList);

            videoList.RefreshLoadingChanged += OnLoadingChanged;
            Lifetime.OnRetire(() => videoList.RefreshLoadingChanged -= OnLoadingChanged);
        }

        if (ChannelPostsListHost.MountedView is ChannelPostsListView postsList)
        {
            if (ChannelHeaderHost.MountedView is ChannelHeaderView header)
                header.AttachPostsList(postsList);

            postsList.RefreshLoadingChanged += OnLoadingChanged;
            Lifetime.OnRetire(() => postsList.RefreshLoadingChanged -= OnLoadingChanged);
        }

        if (ChannelCommentsSidebarHost.MountedView is CommentsView commentsView)
        {
            commentsView.CloseRequested += OnCommentsCloseRequested;
            Lifetime.OnRetire(() => commentsView.CloseRequested -= OnCommentsCloseRequested);
        }

        UpdateActiveSection(viewModel.State.ActiveSection);
        viewModel.StateChanged += OnViewModelStateChanged;
        postsViewModel.StateChanged += OnPostsViewModelStateChanged;
        Lifetime.OnRetire(() =>
        {
            viewModel.StateChanged -= OnViewModelStateChanged;
            postsViewModel.StateChanged -= OnPostsViewModelStateChanged;
        });
    }

    protected override void OnActivated()
    {
        if (ActivationLifetime is { } active)
        {
            var reg = refreshCoordinator.RegisterActivePage(RefreshAsync, () => IsLoading);
            active.OnRetire(reg.Dispose);
        }

        if (_loaded || string.IsNullOrWhiteSpace(args.Url)) return;
        _loaded = true;
        var batchSize = (ChannelVideoListHost.MountedView as VideoListView)?.GetBatchSize()
                        ?? VideoFeedConstants.DefaultPageSize;
        viewModel.OpenChannelAsync(args.Url, args.Name ?? string.Empty, batchSize, args.InitialSection)
            .FireAndForget(Logger);

        if (args.InitialSection == ChannelSection.Posts)
            postsViewModel.EnsureLoadedAsync(args.Url).FireAndForget(Logger);
    }

    private async Task RefreshAsync()
    {
        try
        {
            if (viewModel.State.ActiveSection == ChannelSection.Posts)
            {
                if (ChannelPostsListHost.MountedView is ChannelPostsListView postsList)
                    await postsList.RefreshAsync().ConfigureAwait(false);
            }
            else if (ChannelVideoListHost.MountedView is VideoListView videoList)
            {
                await videoList.RefreshAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            ViewAsync.Post(() =>
            {
                if (ChannelHeaderHost.MountedView is ChannelHeaderView header)
                    header.SetHeaderCollapsed(false);
            });
        }
    }

    private void OnViewModelStateChanged(object? sender, ChannelViewState state)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired)
                return;

            UpdateActiveSection(state.ActiveSection);
            if (state.ActiveSection == ChannelSection.Posts)
            {
                var target = !string.IsNullOrWhiteSpace(postsViewModel.State.ChannelUrl)
                    ? postsViewModel.State.ChannelUrl
                    : !string.IsNullOrWhiteSpace(state.ChannelId)
                        ? $"https://www.youtube.com/channel/{state.ChannelId}"
                        : state.Url ?? args.Url;
                if (!string.IsNullOrWhiteSpace(target))
                    postsViewModel.EnsureLoadedAsync(target).FireAndForget(Logger);
            }
            else
            {
                postsViewModel.CloseComments();
            }
        });
    }

    private void OnPostsViewModelStateChanged(object? sender, ChannelPostsViewState state)
    {
        ViewAsync.Post(() =>
        {
            if (IsRetired)
                return;

            SyncCommentsSidebar(state.ActiveCommentsPostId);
        });
    }

    private void SyncCommentsSidebar(string? postId)
    {
        var open = !string.IsNullOrWhiteSpace(postId);
        if (open)
            commentsViewModel.SetPost(postId);

        if (ChannelCommentsSidebarHost.MountedView is CommentsView commentsView)
            commentsView.SetSidebarVisible(open);

        if (Root.ShowSidebar == open)
            return;

        _syncingSidebar = true;
        try
        {
            Root.ShowSidebar = open;
        }
        finally
        {
            _syncingSidebar = false;
        }
    }

    private void OnCommentsSidebarToggled()
    {
        if (IsRetired || _syncingSidebar)
            return;

        var open = Root.ShowSidebar;
        if (ChannelCommentsSidebarHost.MountedView is CommentsView commentsView)
            commentsView.SetSidebarVisible(open);

        if (!open)
            postsViewModel.CloseComments();
    }

    private void OnCommentsCloseRequested(object? sender, EventArgs e)
    {
        postsViewModel.CloseComments();
    }

    private void OpenExternalLink(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            Launcher.LaunchAsync(uri).FireAndForget(Logger);
    }

    private void UpdateActiveSection(ChannelSection section)
    {
        var pageName = section switch
        {
            ChannelSection.Playlists => "playlists",
            ChannelSection.Live => "live",
            ChannelSection.Posts => "posts",
            ChannelSection.Channels => "channels",
            _ => "videos"
        };

        if (!string.Equals(ChannelSectionStack.VisibleChildName, pageName, StringComparison.Ordinal))
        {
            ChannelSectionStack.VisibleChildName = pageName;
            if (ChannelHeaderHost.MountedView is ChannelHeaderView header)
                header.SetActiveSection(section);
            refreshCoordinator.NotifyLoadingChanged();
        }
    }

    private void OnLoadingChanged(object? sender, bool _)
    {
        refreshCoordinator.NotifyLoadingChanged();
    }

    private sealed record ChannelPageState(
        ChannelNavigationState ViewModel,
        double ScrollValue,
        ChannelPostsSnapshot? Posts = null,
        double PostsScrollValue = 0);
}
