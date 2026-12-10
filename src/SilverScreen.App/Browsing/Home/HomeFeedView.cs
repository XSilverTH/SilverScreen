using Adw;
using Giral;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.Home;

[View]
public sealed partial class HomeFeedView(IShellRefreshCoordinator refreshCoordinator)
    : View<Bin>, IFeatureScope
{
    private static readonly ILogger Logger = Log.ForContext<HomeFeedView>();

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<IVideoListSource>(static sp =>
        {
            var browsing = sp.GetRequiredService<BrowsingServices>();
            var account = sp.GetRequiredService<AccountServices>();
            return browsing.HomeFeed.GetVideoListSource(() => account.Auth.StartAuthAsync().FireAndForget(Logger));
        });
    }

    protected override void OnInitialized()
    {
        if (VideoListHost.MountedView is VideoListView list)
        {
            list.RefreshLoadingChanged += OnLoadingChanged;
            Lifetime.OnRetire(() => list.RefreshLoadingChanged -= OnLoadingChanged);
        }
    }

    protected override void OnActivated()
    {
        if (VideoListHost.MountedView is VideoListView list && ActivationLifetime is { } active)
        {
            var reg = refreshCoordinator.RegisterActivePage(list.RefreshAsync, () => list.IsLoading);
            active.OnRetire(reg.Dispose);
        }
    }

    private void OnLoadingChanged(object? sender, bool _)
    {
        refreshCoordinator.NotifyLoadingChanged();
    }
}