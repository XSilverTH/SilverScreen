using Gio;
using GObject;
using Serilog;
using SilverScreen.Core.Common;

namespace SilverScreen.Shell;

/// <summary>
///     Event-driven OS network availability monitor backed by GLib's <see cref="NetworkMonitor" />.
///     Emits changes via D-Bus / NetworkManager without polling.
/// </summary>
public sealed class GioNetworkAvailabilityMonitor : INetworkAvailabilityMonitor
{
    private static readonly ILogger Logger = Log.ForContext<GioNetworkAvailabilityMonitor>();
    private readonly NetworkMonitor? _monitor;
    private readonly SignalHandler<NetworkMonitor, NetworkMonitor.NetworkChangedSignalArgs>? _handler;
    private bool _disposed;

    public GioNetworkAvailabilityMonitor()
    {
        try
        {
            _monitor = NetworkMonitorHelper.GetDefault();
            if (_monitor is not null)
            {
                _handler = (_, args) =>
                {
                    if (_disposed) return;
                    NetworkAvailabilityChanged?.Invoke(this, args.NetworkAvailable);
                };
                _monitor.OnNetworkChanged += _handler;
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Could not initialize GLib NetworkMonitor; falling back to HTTP reachability checks");
            _monitor = null;
        }
    }

    public bool IsNetworkAvailable => _monitor?.GetNetworkAvailable() ?? true;

    public event EventHandler<bool>? NetworkAvailabilityChanged;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_monitor is not null && _handler is not null)
            _monitor.OnNetworkChanged -= _handler;
    }
}
