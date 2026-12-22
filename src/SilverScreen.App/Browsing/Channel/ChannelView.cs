using Giral;
using Gtk;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.Channel;

/// <summary>
///     Pushed navigation destination displaying a channel header and its video uploads.
///     Provides feature-scoped <see cref="ChannelViewModel" /> and <see cref="IVideoListSource" />
///     to its declaratively composed child views via <see cref="IFeatureScope" />.
/// </summary>
[View]
public sealed partial class ChannelView(
    ChannelNavigationArgs args,
    ChannelViewModel viewModel,
    IShellRefreshCoordinator refreshCoordinator)
    : View<Box>, IFeatureScope, INavigationParticipant
{
    private static readonly ILogger Logger = Log.ForContext<ChannelView>();
    private bool _loaded;

    private bool IsLoading => (ChannelVideoListHost.MountedView as VideoListView)?.IsLoading ?? false;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<ChannelViewModel>();
        services.AddScoped<IVideoListSource>(static sp => sp.GetRequiredService<ChannelViewModel>());
    }

    public object SaveState()
    {
        return new ChannelPageState(
            viewModel.CaptureNavigationState(),
            (ChannelVideoListHost.MountedView as VideoListView)?.Vadjustment?.Value ?? 0);
    }

    public void RestoreState(object? state)
    {
        if (state is not ChannelPageState saved)
            return;

        _loaded = true;
        viewModel.RestoreNavigationState(saved.ViewModel);
        if (ChannelVideoListHost.MountedView is VideoListView videoList)
            videoList.RestoreScrollValue(saved.ScrollValue);
    }

    protected override void OnInitialized()
    {
        if (ChannelVideoListHost.MountedView is VideoListView videoList)
        {
            if (ChannelHeaderHost.MountedView is ChannelHeaderView header)
                header.AttachVideoList(videoList);

            videoList.RefreshLoadingChanged += OnLoadingChanged;
            Lifetime.OnRetire(() => videoList.RefreshLoadingChanged -= OnLoadingChanged);
        }

        UpdateActiveSection(viewModel.State.ActiveSection);
        viewModel.StateChanged += OnViewModelStateChanged;
        Lifetime.OnRetire(() => viewModel.StateChanged -= OnViewModelStateChanged);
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
        viewModel.OpenChannelAsync(args.Url, args.Name ?? string.Empty, batchSize).FireAndForget(Logger);
    }

    private async Task RefreshAsync()
    {
        if (ChannelVideoListHost.MountedView is not VideoListView videoList)
            return;

        try
        {
            await videoList.RefreshAsync().ConfigureAwait(false);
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
            if (!IsRetired)
                UpdateActiveSection(state.ActiveSection);
        });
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
            ChannelSectionStack.VisibleChildName = pageName;
    }

    private void OnLoadingChanged(object? sender, bool _)
    {
        refreshCoordinator.NotifyLoadingChanged();
    }

    private sealed record ChannelPageState(ChannelNavigationState ViewModel, double ScrollValue);
}