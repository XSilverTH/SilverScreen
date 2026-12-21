namespace SilverScreen.Core.Player;

/// <summary>
///     In-memory, session-only pause state for YouTube watch history reporting.
///     Resets automatically when the application restarts.
/// </summary>
public interface IWatchHistoryPauseState
{
    bool IsPaused { get; }
    event EventHandler? Changed;
    void SetPaused(bool paused);
}

/// <summary>Default thread-safe implementation of <see cref="IWatchHistoryPauseState" />.</summary>
public sealed class WatchHistoryPauseState : IWatchHistoryPauseState
{
    private int _isPaused;

    public bool IsPaused => Volatile.Read(ref _isPaused) != 0;

    public event EventHandler? Changed;

    public void SetPaused(bool paused)
    {
        var next = paused ? 1 : 0;
        if (Interlocked.Exchange(ref _isPaused, next) == next)
            return;

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
