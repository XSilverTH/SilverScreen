using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;
using Serilog;
using SilverScreen.Browsing.Channel;
using SilverScreen.Browsing.Search;
using SilverScreen.Core.Common;

namespace SilverScreen.Shell.Navigation;

/// <summary>Application pages represented in shell navigation.</summary>
public enum NavigationPage
{
    Home,
    Subscriptions,
    History,
    Library,
    Search,
    Channel,
    Player
}

/// <summary>Represents a navigated page and its optional typed parameter payload.</summary>
public sealed record NavigationEntry(NavigationPage Page, object? Parameter = null)
{
    public string DisplayTitle => Page switch
    {
        NavigationPage.Home => "Home",
        NavigationPage.Subscriptions => "Subscriptions",
        NavigationPage.History => "History",
        NavigationPage.Library => "Library",
        NavigationPage.Search => Parameter is string q && !string.IsNullOrWhiteSpace(q) ? $"Search: {q}" : "Search",
        NavigationPage.Channel => Parameter is ChannelNavigationArgs c && !string.IsNullOrWhiteSpace(c.Name) ? c.Name : "Channel",
        NavigationPage.Player => "Player",
        _ => Page.ToString()
    };
}

public sealed class NavigationPageChangedEventArgs(
    NavigationEntry previousEntry,
    NavigationEntry currentEntry,
    bool isBackNavigation = false) : EventArgs
{
    public NavigationEntry PreviousEntry { get; } = previousEntry;
    public NavigationEntry CurrentEntry { get; } = currentEntry;
    public NavigationPage PreviousPage => PreviousEntry.Page;
    public NavigationPage CurrentPage => CurrentEntry.Page;
    public object? PreviousParameter => PreviousEntry.Parameter;
    public object? CurrentParameter => CurrentEntry.Parameter;
    public bool IsBackNavigation { get; } = isBackNavigation;
}

/// <summary>
///     Window-scoped navigation coordinator built on Giral's <see cref="NavigationController" />
///     (over <see cref="Adw.NavigationView" />) and <see cref="DestinationSelector" />
///     (over <see cref="Adw.ViewStack" />), plus lazy player presentation.
/// </summary>
public sealed class ShellNavigator : INavigationService, INotifyPropertyChanged, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<ShellNavigator>();

    private static readonly Dictionary<NavigationPage, string> PrimaryTabIds = new()
    {
        [NavigationPage.Home] = "home",
        [NavigationPage.Subscriptions] = "subscriptions",
        [NavigationPage.History] = "history",
        [NavigationPage.Library] = "library"
    };

    private static readonly Dictionary<string, NavigationPage> PrimaryTabsById = new(StringComparer.Ordinal)
    {
        ["home"] = NavigationPage.Home,
        ["subscriptions"] = NavigationPage.Subscriptions,
        ["history"] = NavigationPage.History,
        ["library"] = NavigationPage.Library
    };

    private readonly Stack<NavigationEntry> _backStack = new();
    private NavigationEntry _currentEntry = new(NavigationPage.Home);
    private NavigationController? _navigationController;
    private DestinationSelector? _destinationSelector;
    private ShellPrimaryView? _primaryView;
    private Action<ShellPrimaryView>? _onPrimaryViewReady;
    private Func<bool, Task>? _setPlayerVisibleAsync;
    private IUiDispatcher? _dispatcher;
    private bool _syncingHost;
    private bool _disposed;

    public NavigationPage CurrentPage => _currentEntry.Page;
    public NavigationEntry CurrentEntry => _currentEntry;
    public NavigationEntry? PreviousEntry => _backStack.Count > 0 ? _backStack.Peek() : null;
    public NavigationPage? PreviousPage => _backStack.Count > 0 ? _backStack.Peek().Page : null;
    public object? CurrentParameter => _currentEntry.Parameter;
    public object? PreviousParameter => _backStack.Count > 0 ? _backStack.Peek().Parameter : null;
    public bool CanGoBack => _backStack.Count > 0;
    public bool IsInPlayer => _currentEntry.Page == NavigationPage.Player;
    public bool ShowShellBackButton => CanGoBack && _currentEntry.Page is NavigationPage.Search or NavigationPage.Channel;
    public string BackTooltipText => PreviousEntry is { } prev ? $"Back to {prev.DisplayTitle}" : "Back";

    public event EventHandler<NavigationPageChangedEventArgs>? PageChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void NotifyPrimaryViewReady(ShellPrimaryView primaryView)
    {
        _primaryView = primaryView;
        _onPrimaryViewReady?.Invoke(primaryView);
    }

    internal void WhenPrimaryViewReady(Action<ShellPrimaryView> callback)
    {
        _onPrimaryViewReady = callback;
        if (_primaryView is { } existing)
            callback(existing);
    }

    /// <summary>Attaches Giral's native navigation hosts owned by <see cref="MainWindow" />.</summary>
    internal void AttachHosts(
        NavigationController navigationController,
        DestinationSelector destinationSelector,
        Func<bool, Task> setPlayerVisibleAsync,
        IUiDispatcher dispatcher)
    {
        _navigationController = navigationController ?? throw new ArgumentNullException(nameof(navigationController));
        _destinationSelector = destinationSelector ?? throw new ArgumentNullException(nameof(destinationSelector));
        _setPlayerVisibleAsync = setPlayerVisibleAsync ?? throw new ArgumentNullException(nameof(setPlayerVisibleAsync));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _navigationController.Navigated += OnNativeNavigated;
        _destinationSelector.SelectionChanged += OnNativeTabSelected;
    }

    internal void DetachHosts()
    {
        if (_navigationController is not null)
        {
            _navigationController.Navigated -= OnNativeNavigated;
            _navigationController = null;
        }

        if (_destinationSelector is not null)
        {
            _destinationSelector.SelectionChanged -= OnNativeTabSelected;
            _destinationSelector = null;
        }

        _setPlayerVisibleAsync = null;
        _dispatcher = null;
    }

    public static bool IsPrimaryTab(NavigationPage page) => PrimaryTabIds.ContainsKey(page);

    public static string? GetPrimaryTabId(NavigationPage page) =>
        PrimaryTabIds.TryGetValue(page, out var id) ? id : null;

    public bool NavigateTo(NavigationPage page, object? parameter = null)
    {
        if (_disposed || !Enum.IsDefined(page))
            return false;

        var target = new NavigationEntry(page, parameter);
        if (_currentEntry == target)
            return false;

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => NavigateTo(page, parameter));
            return true;
        }

        return NavigateInternal(target, pushToBackStack: true, isBackNavigation: false);
    }

    public bool NavigateToChannel(string channelUrl, string? channelName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelUrl);
        return NavigateTo(NavigationPage.Channel, new ChannelNavigationArgs(channelUrl.Trim(), channelName));
    }

    public bool NavigateToSearch(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        return NavigateTo(NavigationPage.Search, query.Trim());
    }

    public bool NavigateToPlayer() => NavigateTo(NavigationPage.Player);

    public bool GoBack()
    {
        if (_disposed || _backStack.Count == 0)
            return false;

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => GoBack());
            return true;
        }

        var target = _backStack.Pop();
        return NavigateInternal(target, pushToBackStack: false, isBackNavigation: true);
    }

    private bool NavigateInternal(NavigationEntry target, bool pushToBackStack, bool isBackNavigation)
    {
        var previous = _currentEntry;

        if (IsPrimaryTab(target.Page))
        {
            _backStack.Clear();
        }
        else if (pushToBackStack && previous.Page != NavigationPage.Player)
        {
            _backStack.Push(previous);
        }

        _currentEntry = target;
        SyncNativeHosts(previous, target, isBackNavigation);
        NotifyStateChanged(previous, target, isBackNavigation);
        return true;
    }

    private void SyncNativeHosts(NavigationEntry previous, NavigationEntry target, bool isBackNavigation)
    {
        if (_navigationController is null || _destinationSelector is null || _setPlayerVisibleAsync is null)
            return;

        SyncNativeHostsAsync(previous, target, isBackNavigation).FireAndForget(Logger);
    }

    private async Task SyncNativeHostsAsync(NavigationEntry previous, NavigationEntry target, bool isBackNavigation)
    {
        var nav = _navigationController;
        var tabs = _destinationSelector;
        var setPlayer = _setPlayerVisibleAsync;
        if (nav is null || tabs is null || setPlayer is null || _disposed)
            return;

        _syncingHost = true;
        try
        {
            if (target.Page == NavigationPage.Player)
            {
                await setPlayer(true);
                return;
            }

            if (previous.Page == NavigationPage.Player)
                await setPlayer(false);

            if (IsPrimaryTab(target.Page))
            {
                if (nav.CanGoBack)
                    await nav.PopToRootAsync();
                await nav.ClearCacheAsync();
                if (PrimaryTabIds.TryGetValue(target.Page, out var tabId))
                    await tabs.SelectAsync(tabId);
            }
            else if (isBackNavigation)
            {
                if (previous.Page != NavigationPage.Player && nav.CanGoBack)
                    await nav.BackAsync();
            }
            else if (target.Page == NavigationPage.Channel && target.Parameter is ChannelNavigationArgs channelArgs)
            {
                var route = NavigationRoute.For<ChannelView, ChannelNavigationArgs, NavigationUnit>(
                    target.DisplayTitle,
                    NavigationCachePolicy.PerDestination);
                await nav.PushAsync(route, channelArgs);
            }
            else if (target.Page == NavigationPage.Search)
            {
                var query = target.Parameter as string ?? string.Empty;
                var route = NavigationRoute.For<SearchResultsView, string, NavigationUnit>(
                    target.DisplayTitle,
                    NavigationCachePolicy.PerDestination);
                await nav.PushAsync(route, query);
            }
        }
        finally
        {
            _syncingHost = false;
        }
    }

    private void OnNativeTabSelected(object? sender, EventArgs args)
    {
        if (_syncingHost || _disposed || _destinationSelector?.SelectedId is not { } selectedId)
            return;

        if (!PrimaryTabsById.TryGetValue(selectedId, out var page))
            return;

        // Switching tabs from a detail page or another tab clears detail back history.
        if (_currentEntry.Page == page && _backStack.Count == 0)
            return;

        var previous = _currentEntry;
        _backStack.Clear();
        _currentEntry = new NavigationEntry(page);

        if (_navigationController is { CanGoBack: true } nav)
        {
            _syncingHost = true;
            PopToRootAfterTabSwitchAsync(nav).FireAndForget(Logger);
        }

        NotifyStateChanged(previous, _currentEntry, isBackNavigation: false);
    }

    private async Task PopToRootAfterTabSwitchAsync(NavigationController nav)
    {
        try
        {
            await nav.PopToRootAsync();
            await nav.ClearCacheAsync();
        }
        finally
        {
            _syncingHost = false;
        }
    }

    private void OnNativeNavigated(object? sender, EventArgs args)
    {
        if (_syncingHost || _disposed || _navigationController is null)
            return;

        // Handle native Adw.NavigationView pop (e.g. swipe-back gesture)
        if (_currentEntry.Page is NavigationPage.Channel or NavigationPage.Search &&
            _backStack.Count > 0 &&
            _navigationController.Depth <= _backStack.Count)
        {
            var previous = _currentEntry;
            _currentEntry = _backStack.Pop();
            NotifyStateChanged(previous, _currentEntry, isBackNavigation: true);
        }
    }

    private void NotifyStateChanged(NavigationEntry previous, NavigationEntry current, bool isBackNavigation)
    {
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(CurrentEntry));
        OnPropertyChanged(nameof(PreviousEntry));
        OnPropertyChanged(nameof(PreviousPage));
        OnPropertyChanged(nameof(CurrentParameter));
        OnPropertyChanged(nameof(PreviousParameter));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(IsInPlayer));
        OnPropertyChanged(nameof(ShowShellBackButton));
        OnPropertyChanged(nameof(BackTooltipText));

        PageChanged?.Invoke(this, new NavigationPageChangedEventArgs(previous, current, isBackNavigation));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DetachHosts();
        _backStack.Clear();
        PageChanged = null;
        PropertyChanged = null;
    }
}
