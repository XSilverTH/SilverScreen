using Adw;
using Giral;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Account.Auth;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.History;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.History;

[View]
public sealed partial class HistoryFeedView(
    HistoryViewModel viewModel,
    IShellRefreshCoordinator refreshCoordinator)
    : View<Bin>, IFeatureScope
{
    private static readonly ILogger Logger = Log.ForContext<HistoryFeedView>();

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<HistoryViewModel>(static sp =>
        {
            var auth = sp.GetRequiredService<INativeAuthService>();
            return new HistoryViewModel(
                sp.GetRequiredService<IAuthenticatedHistoryService>(),
                sp.GetRequiredService<ISessionService>(),
                () => auth.StartAuthAsync().FireAndForget(Logger));
        });
        services.AddScoped<IVideoListSource>(static sp => sp.GetRequiredService<HistoryViewModel>());
    }

    protected override void OnInitialized()
    {
        if (VideoListHost.MountedView is not VideoListView list) return;
        list.RefreshLoadingChanged += OnLoadingChanged;
        Lifetime.OnRetire(() => list.RefreshLoadingChanged -= OnLoadingChanged);
    }

    protected override void OnActivated()
    {
        if (VideoListHost.MountedView is not VideoListView list || ActivationLifetime is not { } active) return;
        var reg = refreshCoordinator.RegisterActivePage(list.RefreshAsync, () => list.IsLoading);
        active.OnRetire(reg.Dispose);
        viewModel.LoadAsync(list.GetBatchSize()).FireAndForget(Logger);
    }

    private void OnLoadingChanged(object? sender, bool _)
    {
        refreshCoordinator.NotifyLoadingChanged();
    }
}