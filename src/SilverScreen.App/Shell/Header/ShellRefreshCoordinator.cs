namespace SilverScreen.Shell.Header;

public sealed class ShellRefreshCoordinator : IShellRefreshCoordinator
{
    private readonly List<Registration> _registrations = [];
    private Func<bool>? _fallbackIsLoadingHandler;
    private Func<Task>? _fallbackRefreshHandler;

    public bool IsLoading =>
        _registrations.Count > 0
            ? _registrations[^1].IsLoadingHandler()
            : _fallbackIsLoadingHandler?.Invoke() ?? false;

    public event EventHandler<bool>? LoadingChanged;

    public void RegisterHandler(Func<Task> refreshHandler, Func<bool> isLoadingHandler)
    {
        _fallbackRefreshHandler = refreshHandler ?? throw new ArgumentNullException(nameof(refreshHandler));
        _fallbackIsLoadingHandler = isLoadingHandler ?? throw new ArgumentNullException(nameof(isLoadingHandler));
        NotifyLoadingChanged();
    }

    public IDisposable RegisterActivePage(Func<Task> refreshHandler, Func<bool> isLoadingHandler)
    {
        ArgumentNullException.ThrowIfNull(refreshHandler);
        ArgumentNullException.ThrowIfNull(isLoadingHandler);
        var reg = new Registration(this, refreshHandler, isLoadingHandler);
        _registrations.Add(reg);
        NotifyLoadingChanged();
        return reg;
    }

    public Task RefreshActivePageAsync()
    {
        if (_registrations.Count > 0)
            return _registrations[^1].RefreshHandler();
        return _fallbackRefreshHandler is not null ? _fallbackRefreshHandler() : Task.CompletedTask;
    }

    public void NotifyLoadingChanged()
    {
        LoadingChanged?.Invoke(this, IsLoading);
    }

    private void Remove(Registration reg)
    {
        if (_registrations.Remove(reg))
            NotifyLoadingChanged();
    }

    private sealed class Registration(
        ShellRefreshCoordinator owner,
        Func<Task> refreshHandler,
        Func<bool> isLoadingHandler) : IDisposable
    {
        private bool _disposed;
        public Func<Task> RefreshHandler { get; } = refreshHandler;
        public Func<bool> IsLoadingHandler { get; } = isLoadingHandler;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            owner.Remove(this);
        }
    }
}
