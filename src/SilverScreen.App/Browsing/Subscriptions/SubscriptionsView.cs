using Giral;
using Gtk;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Account.Auth;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Browsing.Subscriptions;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.Subscriptions;

/// <summary>Feature-scoped bridge between the channel bar, channel pills, and video grid.</summary>
public sealed class SubscriptionsBarActions
{
    public Func<int> GetBatchSize { get; set; } = static () => VideoFeedConstants.DefaultPageSize;
    public Action? FocusAllButton { get; set; }
}

[View]
public sealed partial class SubscriptionsView(
    SubscriptionsViewModel viewModel,
    SubscriptionsBarActions barActions,
    IShellRefreshCoordinator refreshCoordinator)
    : View<Box>, IFeatureScope
{
    private static readonly ILogger Logger = Log.ForContext<SubscriptionsView>();
    private bool _loaded;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped(static sp => new SubscriptionsViewModel(
            sp.GetRequiredService<IAuthenticatedSubscriptionsService>(),
            sp.GetRequiredService<IChannelService>(),
            sp.GetRequiredService<ISessionService>(),
            subscribeSessionEvents: true,
            openWebLogin: null,
            authService: sp.GetService<INativeAuthService>()));
        services.AddScoped<IVideoListSource>(static sp => sp.GetRequiredService<SubscriptionsViewModel>());
        services.AddScoped<SubscriptionsBarActions>();
    }

    public bool IsLoading =>
        viewModel.State.IsLoading ||
        ((SubscriptionsVideoListHost.MountedView as VideoListView)?.IsLoading ?? false);

    protected override void OnInitialized()
    {
        ViewBindings.Observe(viewModel, static vm => vm.State, _ => refreshCoordinator.NotifyLoadingChanged());

        if (SubscriptionsVideoListHost.MountedView is VideoListView videoList)
        {
            barActions.GetBatchSize = videoList.GetBatchSize;
            videoList.RefreshLoadingChanged += OnLoadingChanged;
            Lifetime.OnRetire(() => videoList.RefreshLoadingChanged -= OnLoadingChanged);
        }
    }

    protected override void OnActivated()
    {
        if (ActivationLifetime is { } active &&
            SubscriptionsVideoListHost.MountedView is VideoListView videoList)
        {
            var reg = refreshCoordinator.RegisterActivePage(videoList.RefreshAsync, () => IsLoading);
            active.OnRetire(reg.Dispose);

            if (!_loaded)
            {
                _loaded = true;
                viewModel.LoadAsync(videoList.GetBatchSize()).FireAndForget(Logger);
            }
        }
    }

    private void OnLoadingChanged(object? sender, bool _) =>
        refreshCoordinator.NotifyLoadingChanged();
}
