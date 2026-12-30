using Adw;
using Giral;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Browsing.Posts;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using SilverScreen.Player.Comments;

namespace SilverScreen.Browsing.Channel;

/// <summary>
///     Displays a channel profile and its browsing tabs, with a comments sidebar for community posts.
///     Provides feature-scoped view models and services to its declaratively composed child views
///     via <see cref="IFeatureScope" />.
/// </summary>
[View]
public sealed partial class ChannelView(
    ChannelNavigationArgs args,
    ChannelViewModel viewModel,
    ChannelPostsViewModel postsViewModel,
    CommentsViewModel commentsViewModel,
    IChannelService channelService,
    IShellRefreshCoordinator refreshCoordinator)
    : View<OverlaySplitView>, IFeatureScope, INavigationParticipant
{
    private static readonly ILogger Logger = Log.ForContext<ChannelView>();
    private ChannelSectionGrid<FeaturedChannel>? _featuredChannelsGrid;
    private bool _loaded;
    private ChannelSectionGrid<ChannelPlaylist>? _playlistsGrid;
    private bool _syncingSidebar;

    private bool IsLoading => viewModel.State.ActiveSection switch
    {
        ChannelSection.Videos => (ChannelVideoListHost.MountedView as VideoListView)?.IsLoading ?? false,
        ChannelSection.Posts => postsViewModel.IsBusy,
        var section => GetSectionView(section)?.IsLoading ?? false
    };

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<ChannelViewModel>();
        services.AddScoped<IVideoListSource>(static sp => sp.GetRequiredService<ChannelViewModel>());
        PostCommentsFeature.RegisterPostCommentsAndLinks<ChannelPostsViewModel>(
            services, static vm => vm.OpenExternalLink);
    }

    public object SaveState()
    {
        return new ChannelPageState(
            viewModel.CaptureNavigationState(),
            (ChannelVideoListHost.MountedView as VideoListView)?.Vadjustment?.Value ?? 0,
            postsViewModel.CaptureSnapshot(),
            (ChannelPostsListHost.MountedView as ChannelPostsListView)?.Vadjustment?.Value ?? 0,
            GetSectionView(ChannelSection.Playlists)?.CaptureState(),
            GetSectionView(ChannelSection.Live)?.CaptureState(),
            GetSectionView(ChannelSection.Channels)?.CaptureState());
    }

    public void RestoreState(object? state)
    {
        if (state is not ChannelPageState saved)
            return;

        _loaded = true;
        GetSectionView(ChannelSection.Playlists)?.RestoreState(saved.Playlists);
        GetSectionView(ChannelSection.Live)?.RestoreState(saved.Live);
        GetSectionView(ChannelSection.Channels)?.RestoreState(saved.Channels);

        if (saved.Posts is not null)
            postsViewModel.RestoreSnapshot(saved.Posts);
        if (ChannelPostsListHost.MountedView is ChannelPostsListView postsList)
            postsList.RestoreScrollValue(saved.PostsScrollValue);

        viewModel.RestoreNavigationState(saved.ViewModel);
        if (ChannelVideoListHost.MountedView is VideoListView videoList)
            videoList.RestoreScrollValue(saved.ScrollValue);
    }

    protected override void OnInitialized()
    {
        postsViewModel.OpenExternalLinkRequested = OpenExternalLink;
        Lifetime.OnRetire(() => postsViewModel.OpenExternalLinkRequested = null);

        _playlistsGrid = new ChannelSectionGrid<ChannelPlaylist>(
            ViewAsync,
            new ChannelSectionGrid<ChannelPlaylist>.Copy(
                "No playlists", "This channel has no playlists to show.",
                "Could not load playlists", "Loading more playlists…", "view-list-symbolic"),
            channelService.GetPlaylistsPageAsync,
            static playlist => playlist.Id,
            (grid, model) => ViewBindings.BindItems(grid)
                .ItemsSource(model).Selection(ItemSelectionMode.None).PreserveScroll()
                .Template<ChannelPlaylistCardView>().Connect());
        ChannelPlaylistsSlot.Child = _playlistsGrid.Widget;
        Lifetime.OnRetire(_playlistsGrid.Dispose);

        _featuredChannelsGrid = new ChannelSectionGrid<FeaturedChannel>(
            ViewAsync,
            new ChannelSectionGrid<FeaturedChannel>.Copy(
                "No featured channels", "This creator has not featured any channels.",
                "Could not load featured channels", "Loading more channels…", "system-users-symbolic"),
            channelService.GetFeaturedChannelsPageAsync,
            static channel => channel.Url,
            (grid, model) => ViewBindings.BindItems(grid)
                .ItemsSource(model).Selection(ItemSelectionMode.None).PreserveScroll()
                .Template<ChannelFeaturedCardView>().Connect(),
            4);
        ChannelFeaturedChannelsSlot.Child = _featuredChannelsGrid.Widget;
        Lifetime.OnRetire(_featuredChannelsGrid.Dispose);

        var header = ChannelHeaderHost.MountedView as ChannelHeaderView;
        if (ChannelVideoListHost.MountedView is VideoListView videoList)
        {
            header?.AttachVideoList(videoList);
            videoList.RefreshLoadingChanged += OnLoadingChanged;
            Lifetime.OnRetire(() => videoList.RefreshLoadingChanged -= OnLoadingChanged);
        }

        if (ChannelPostsListHost.MountedView is ChannelPostsListView postsList)
        {
            header?.AttachSectionScroller(ChannelSection.Posts, postsList.ScrolledWindow);
            postsList.RefreshLoadingChanged += OnLoadingChanged;
            Lifetime.OnRetire(() => postsList.RefreshLoadingChanged -= OnLoadingChanged);
        }

        AttachSection(ChannelSection.Playlists, header);
        AttachSection(ChannelSection.Live, header);
        AttachSection(ChannelSection.Channels, header);
        header?.SetActiveSection(viewModel.State.ActiveSection);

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
        ShowSection(viewModel.State);
    }

    private async Task RefreshAsync()
    {
        try
        {
            var refresh = viewModel.State.ActiveSection switch
            {
                ChannelSection.Videos => (ChannelVideoListHost.MountedView as VideoListView)?.RefreshAsync(),
                ChannelSection.Posts => (ChannelPostsListHost.MountedView as ChannelPostsListView)?.RefreshAsync(),
                var section => GetSectionView(section)?.RefreshAsync()
            };
            if (refresh is not null)
                await refresh.ConfigureAwait(false);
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
        ViewAsync.Post(() => ShowSection(viewModel.State));
    }

    private void ShowSection(ChannelViewState state)
    {
        UpdateActiveSection(state.ActiveSection);
        if (!_loaded || state.Url is null)
            return;

        if (state.ActiveSection == ChannelSection.Posts)
        {
            var target = postsViewModel.State.ChannelUrl ?? state.Url;
            postsViewModel.EnsureLoadedAsync(target).FireAndForget(Logger);
            return;
        }

        postsViewModel.CloseComments();
        GetSectionView(state.ActiveSection)?.SetChannel(args.Url, state.Name);
    }

    private IChannelSectionView? GetSectionView(ChannelSection section)
    {
        return section switch
        {
            ChannelSection.Playlists => _playlistsGrid,
            ChannelSection.Live => ChannelLiveHost.MountedView as IChannelSectionView,
            ChannelSection.Channels => _featuredChannelsGrid,
            _ => null
        };
    }

    private void AttachSection(ChannelSection section, ChannelHeaderView? header)
    {
        if (GetSectionView(section) is not { } view)
            return;

        header?.AttachSectionScroller(section, view.ScrolledWindow);
        view.RefreshLoadingChanged += OnLoadingChanged;
        Lifetime.OnRetire(() => view.RefreshLoadingChanged -= OnLoadingChanged);
    }

    private void OnPostsViewModelStateChanged(object? sender, ChannelPostsViewState state)
    {
        ViewAsync.Post(() =>
        {
            if (!IsRetired)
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
        ChannelPostsSnapshot? Posts,
        double PostsScrollValue,
        object? Playlists,
        object? Live,
        object? Channels);
}