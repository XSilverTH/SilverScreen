namespace SilverScreen.Shell;

/// <summary>
///     Tracks a pending search query or URL passed on the command line (including forwarded
///     secondary single-instance invocations) so the active <see cref="MainWindow" /> can open it.
/// </summary>
public sealed class InitialQueryState
{
    private readonly Lock _lock = new();
    private string? _pendingQuery;
    private Action<string>? _handler;

    public void Submit(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return;

        Action<string>? handler;
        var trimmed = query.Trim();
        lock (_lock)
        {
            handler = _handler;
            if (handler is null)
                _pendingQuery = trimmed;
        }

        handler?.Invoke(trimmed);
    }

    public void AttachHandler(Action<string> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string? pending;
        lock (_lock)
        {
            _handler = handler;
            pending = _pendingQuery;
            _pendingQuery = null;
        }

        if (pending is not null)
            handler(pending);
    }

    public void DetachHandler(Action<string> handler)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_handler, handler))
                _handler = null;
        }
    }
}
