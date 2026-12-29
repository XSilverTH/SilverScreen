namespace SilverScreen.Core.Common;

public enum OfflineModeReason
{
    None = 0,
    Manual = 1,
    UnreachableOnStartup = 2
}

public sealed class OfflineModeChangedEventArgs(bool isOfflineMode, OfflineModeReason reason) : EventArgs
{
    public bool IsOfflineMode { get; } = isOfflineMode;
    public OfflineModeReason Reason { get; } = reason;
}

/// <summary>
///     Event-driven OS network availability monitor (backed by GLib's <c>GNetworkMonitor</c> on Linux).
/// </summary>
public interface INetworkAvailabilityMonitor : IDisposable
{
    bool IsNetworkAvailable { get; }
    event EventHandler<bool>? NetworkAvailabilityChanged;
}

/// <summary>
///     Coordinates application-wide Offline Mode, startup YouTube reachability detection,
///     and event-driven connectivity restoration notifications without periodic polling.
/// </summary>
public interface IOfflineModeService : IDisposable
{
    bool IsOfflineMode { get; }
    OfflineModeReason Reason { get; }
    bool IsStartupProbeComplete { get; }

    event EventHandler<OfflineModeChangedEventArgs>? OfflineModeChanged;
    event EventHandler? ConnectivityRestored;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    void SetOfflineMode(bool offline, OfflineModeReason reason = OfflineModeReason.Manual);
}
