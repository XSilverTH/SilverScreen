using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Infrastructure.YouTube;

namespace SilverScreen.Infrastructure.Common;

/// <summary>
///     Manages application-wide Offline Mode with fast startup YouTube reachability detection
///     via <c>YoutubeAPI</c> and event-driven connectivity restoration via <see cref="INetworkAvailabilityMonitor" />.
/// </summary>
public sealed class OfflineModeService : IOfflineModeService
{
    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly ILogger Logger = Log.ForContext<OfflineModeService>();

    private readonly Func<CancellationToken, Task<bool>> _checkReachabilityAsync;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _lock = new();
    private readonly INetworkAvailabilityMonitor? _networkMonitor;
    private bool _connectivityRestoredNotified;
    private bool _disposed;

    private Task? _initializeTask;
    private bool _isOfflineMode;
    private bool _isStartupProbeComplete;
    private OfflineModeReason _reason = OfflineModeReason.None;
    private int _recoveryCheckInFlight;

    public OfflineModeService(
        IYouTubeClientProvider clientProvider,
        INetworkAvailabilityMonitor? networkMonitor = null)
        : this(
            ct => clientProvider.GetClient().IsReachableAsync(DefaultProbeTimeout, ct),
            networkMonitor)
    {
        ArgumentNullException.ThrowIfNull(clientProvider);
    }

    internal OfflineModeService(
        Func<CancellationToken, Task<bool>> checkReachabilityAsync,
        INetworkAvailabilityMonitor? networkMonitor = null)
    {
        _checkReachabilityAsync =
            checkReachabilityAsync ?? throw new ArgumentNullException(nameof(checkReachabilityAsync));
        _networkMonitor = networkMonitor;

        if (_networkMonitor is not null)
            _networkMonitor.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public bool IsOfflineMode
    {
        get
        {
            lock (_lock)
            {
                return _isOfflineMode;
            }
        }
    }

    public OfflineModeReason Reason
    {
        get
        {
            lock (_lock)
            {
                return _reason;
            }
        }
    }

    public bool IsStartupProbeComplete
    {
        get
        {
            lock (_lock)
            {
                return _isStartupProbeComplete;
            }
        }
    }

    public event EventHandler<OfflineModeChangedEventArgs>? OfflineModeChanged;
    public event EventHandler? ConnectivityRestored;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _initializeTask ??= RunStartupProbeAsync();
            return _initializeTask.WaitAsync(cancellationToken);
        }
    }

    public void SetOfflineMode(bool offline, OfflineModeReason reason = OfflineModeReason.Manual)
    {
        OfflineModeChangedEventArgs? args = null;
        lock (_lock)
        {
            if (_disposed) return;

            var effectiveReason = offline
                ? reason == OfflineModeReason.None ? OfflineModeReason.Manual : reason
                : OfflineModeReason.None;

            if (_isOfflineMode == offline && _reason == effectiveReason)
                return;

            _isOfflineMode = offline;
            _reason = effectiveReason;
            if (!offline || effectiveReason == OfflineModeReason.Manual)
                _connectivityRestoredNotified = false;

            args = new OfflineModeChangedEventArgs(offline, effectiveReason);
        }

        Logger.Information("Offline mode changed: {IsOffline} (Reason: {Reason})", args.IsOfflineMode, args.Reason);
        OfflineModeChanged?.Invoke(this, args);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        if (_networkMonitor is not null)
            _networkMonitor.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _disposeCts.Dispose();
    }

    private async Task RunStartupProbeAsync()
    {
        try
        {
            if (IsOfflineMode)
                return;

            if (_networkMonitor is { IsNetworkAvailable: false })
            {
                Logger.Information("OS reports no network available on startup; entering Offline Mode immediately");
                SetOfflineMode(true, OfflineModeReason.UnreachableOnStartup);
                return;
            }

            var reachable = await SafeProbeAsync(_disposeCts.Token).ConfigureAwait(false);
            if (!reachable && !IsOfflineMode)
            {
                Logger.Information("YouTube unreachable on startup; entering Offline Mode");
                SetOfflineMode(true, OfflineModeReason.UnreachableOnStartup);
            }
        }
        finally
        {
            lock (_lock)
            {
                _isStartupProbeComplete = true;
            }
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, bool isAvailable)
    {
        if (!isAvailable)
        {
            lock (_lock)
            {
                _connectivityRestoredNotified = false;
            }

            return;
        }

        lock (_lock)
        {
            if (_disposed || !_isOfflineMode || _reason != OfflineModeReason.UnreachableOnStartup ||
                _connectivityRestoredNotified)
                return;
        }

        if (Interlocked.CompareExchange(ref _recoveryCheckInFlight, 1, 0) != 0)
            return;

        _ = CheckConnectivityRestoredAsync();
    }

    private async Task CheckConnectivityRestoredAsync()
    {
        try
        {
            var reachable = await SafeProbeAsync(_disposeCts.Token).ConfigureAwait(false);
            if (!reachable)
                return;

            var shouldNotify = false;
            lock (_lock)
            {
                if (!_disposed && _isOfflineMode && _reason == OfflineModeReason.UnreachableOnStartup &&
                    !_connectivityRestoredNotified)
                {
                    _connectivityRestoredNotified = true;
                    shouldNotify = true;
                }
            }

            if (shouldNotify)
            {
                Logger.Information("YouTube connectivity restored while in auto-enabled Offline Mode");
                ConnectivityRestored?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Connectivity restoration check failed");
        }
        finally
        {
            Interlocked.Exchange(ref _recoveryCheckInFlight, 0);
        }
    }

    private async Task<bool> SafeProbeAsync(CancellationToken ct)
    {
        try
        {
            return await _checkReachabilityAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "YouTube reachability probe failed");
            return false;
        }
    }
}