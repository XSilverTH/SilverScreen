using Adw;
using Giral;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.Search;

/// <summary>
///     Pushed navigation destination displaying search results for a query, preserving
///     state and scroll position across back navigation via <see cref="INavigationParticipant" />.
/// </summary>
[View]
public sealed partial class SearchResultsView(
    string query,
    SearchViewModel viewModel,
    IShellRefreshCoordinator refreshCoordinator)
    : View<Bin>, IFeatureScope, INavigationParticipant
{
    private static readonly ILogger Logger = Log.ForContext<SearchResultsView>();
    private bool _loaded;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<IVideoListSource>(static sp => sp.GetRequiredService<SearchViewModel>());
    }

    public object? SaveState()
    {
        return new SearchPageState(
            viewModel.CaptureNavigationState(),
            (VideoListHost.MountedView as VideoListView)?.Vadjustment?.Value ?? 0);
    }

    public void RestoreState(object? state)
    {
        if (state is not SearchPageState saved)
            return;

        _loaded = true;
        viewModel.RestoreNavigationState(saved.ViewModel);
        if (VideoListHost.MountedView is VideoListView list)
            list.RestoreScrollValue(saved.ScrollValue);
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

            if (!_loaded && !string.IsNullOrWhiteSpace(query) &&
                !string.Equals(viewModel.CurrentQuery, query, StringComparison.Ordinal))
            {
                _loaded = true;
                viewModel.SubmitAsync(query, list.GetBatchSize()).FireAndForget(Logger);
            }
            else
            {
                _loaded = true;
            }
        }
    }

    private void OnLoadingChanged(object? sender, bool _)
    {
        refreshCoordinator.NotifyLoadingChanged();
    }

    private sealed record SearchPageState(SearchNavigationState ViewModel, double ScrollValue);
}