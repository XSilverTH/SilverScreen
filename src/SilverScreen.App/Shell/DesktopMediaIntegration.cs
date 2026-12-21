using System.Diagnostics;
using System.Text;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.DBus;
using SilverScreen.Infrastructure.Player;
using Tmds.DBus.Protocol;
using Functions = GLib.Functions;
using TimeSpan = System.TimeSpan;

namespace SilverScreen.Shell;

public interface IDesktopPlaybackController
{
    void NextVideo();
    void PreviousVideo();
    void SetPaused(bool paused);
    void TogglePause();
    void Stop();
    void SeekRelative(double seconds);
    void SeekAbsolute(double seconds);
    void SetSpeed(double speed);
    void SetVolume(double volume);
}

/// <summary>Publishes embedded playback to desktop media controls and keeps the display awake while it is playing.</summary>
public sealed class DesktopMediaIntegration(
    Action raiseRequested,
    Func<Window?>? windowProvider = null,
    IUiDispatcher? dispatcher = null)
    : IDisposable
{
    private const string MprisObjectPath = "/org/mpris/MediaPlayer2";
    private const string MprisServiceName = "org.mpris.MediaPlayer2.SilverScreen";
    private const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    private const string PortalServiceName = "org.freedesktop.portal.Desktop";
    private const string ScreenSaverObjectPath = "/org/freedesktop/ScreenSaver";
    private const string ScreenSaverServiceName = "org.freedesktop.ScreenSaver";
    private const string InhibitReason = "Playing video";
    internal const uint PortalIdleInhibitFlag = 8;
    private static readonly TimeSpan PortalResponseTimeout = TimeSpan.FromSeconds(2);

    private static readonly ILogger Logger = Log.ForContext<DesktopMediaIntegration>();
    private readonly Lock _gate = new();
    private readonly DesktopIdleInhibitor _idleInhibitor = new(windowProvider, dispatcher);
    private IDesktopPlaybackController? _controller;
    private DBusConnection? _connection;
    private bool _connectionStarted;
    private bool _disposed;
    private MprisHandler? _mprisHandler;
    private DesktopPlaybackSnapshot _snapshot = DesktopPlaybackSnapshot.Stopped;

    public void AttachController(IDesktopPlaybackController? controller)
    {
        lock (_gate)
        {
            _controller = controller;
        }
    }

    public void Dispose()
    {
        DBusConnection? connection;
        lock (_gate)
        {
            if (_disposed) return;

            _disposed = true;
            connection = _connection;
            _connection = null;
            _mprisHandler?.Dispose();
            _mprisHandler = null;
        }

        _idleInhibitor.Dispose();

        try
        {
            connection?.Dispose();
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Failed to close the desktop D-Bus connection");
        }
    }

    public void UpdatePlayback(PlaybackRequest? request, int playlistIndex, MpvState state)
    {
        var startConnection = false;
        bool isPlaying;
        lock (_gate)
        {
            if (_disposed) return;

            var previous = _snapshot;
            var current = DesktopPlaybackSnapshot.Create(request, playlistIndex, state);
            _snapshot = current;
            isPlaying = current.IsPlaying;
            if (!_connectionStarted && current.HasMedia)
            {
                _connectionStarted = true;
                startConnection = true;
            }

            _mprisHandler?.PublishChanges(previous, current);
        }

        if (startConnection)
            ConnectAsync().FireAndForget(Logger);

        _idleInhibitor.SetPlaying(isPlaying);
    }

    public void ClearPlayback()
    {
        UpdatePlayback(null, -1, MpvState.Idle);
    }

    private async Task ConnectAsync()
    {
        var address = DBusAddress.Session;
        if (address is null)
        {
            Logger.Warning("Desktop media integration is unavailable because there is no D-Bus session bus");
            return;
        }

        try
        {
            using var connection = new DBusConnection(address);
            await connection.ConnectAsync().ConfigureAwait(false);

            var handler = new MprisHandler(this, connection);
            connection.AddMethodHandler(handler);
            await connection.RequestNameAsync(MprisServiceName).ConfigureAwait(false);

            lock (_gate)
            {
                if (_disposed)
                {
                    handler.Dispose();
                    return;
                }

                _connection = connection;
                _mprisHandler = handler;
            }

            handler.PublishInitialState();
            _idleInhibitor.AttachDBusConnection(connection);
            await _idleInhibitor.SyncDbusAsync().ConfigureAwait(false);

            var disconnectReason = await connection.DisconnectedAsync().ConfigureAwait(false);
            if (disconnectReason is not null)
                Logger.Warning(disconnectReason, "Desktop media D-Bus connection was disconnected");
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Desktop media integration is unavailable; continuing without D-Bus support");
        }
        finally
        {
            _idleInhibitor.DetachDBusConnection();
            lock (_gate)
            {
                _connection = null;
                _mprisHandler?.Dispose();
                _mprisHandler = null;
            }
        }
    }

    private DesktopPlaybackSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return _snapshot;
        }
    }

    private IDesktopPlaybackController? GetController()
    {
        lock (_gate)
        {
            return _controller;
        }
    }

    private void Raise()
    {
        Functions.IdleAdd(0, () =>
        {
            lock (_gate)
            {
                if (_disposed) return false;
            }

            raiseRequested();
            return false;
        });
    }

    internal static ObjectPath? TryBuildPortalRequestPath(string? uniqueName, string token)
    {
        if (string.IsNullOrWhiteSpace(uniqueName) || string.IsNullOrWhiteSpace(token))
            return null;

        var sender = uniqueName.TrimStart(':').Replace('.', '_');
        if (string.IsNullOrEmpty(sender))
            return null;

        return new ObjectPath($"/org/freedesktop/portal/desktop/request/{sender}/{token}");
    }

    private static bool IsObjectNotFound(DBusErrorReplyException exception)
    {
        return string.Equals(exception.ErrorName, "org.freedesktop.DBus.Error.UnknownMethod", StringComparison.Ordinal)
               || string.Equals(exception.ErrorName, "org.freedesktop.DBus.Error.UnknownObject",
                   StringComparison.Ordinal)
               || exception.Message.Contains("Object does not exist", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryGetSeekedPosition(DesktopPlaybackSnapshot previous, DesktopPlaybackSnapshot current,
        out long positionMicroseconds)
    {
        positionMicroseconds = current.PositionMicroseconds;
        if (!current.HasMedia)
            return false;

        var trackChanged = !Equals(previous.TrackId, current.TrackId);
        if (trackChanged) return previous.HasMedia || current.PositionMicroseconds > 0;

        if (!previous.HasMedia)
            return false;

        if (!previous.IsPlaying)
            return Math.Abs(current.PositionMicroseconds - previous.PositionMicroseconds) > 100_000;

        var elapsed = previous.Timestamp > 0 && current.Timestamp >= previous.Timestamp
            ? Stopwatch.GetElapsedTime(previous.Timestamp, current.Timestamp)
            : TimeSpan.Zero;
        var expected = previous.PositionMicroseconds + (long)(elapsed.TotalSeconds * previous.Rate * 1_000_000);
        return Math.Abs(current.PositionMicroseconds - expected) > 1_000_000;
    }

    internal readonly record struct PortalInhibitAttemptResult(bool Accepted, ObjectPath Handle);

    internal sealed class DesktopIdleInhibitor : IDisposable
    {
        private readonly SemaphoreSlim _dbusGate = new(1, 1);
        private readonly IUiDispatcher? _dispatcher;
        private readonly Lock _gate = new();
        private readonly Action<bool>? _overrideGtkSync;
        private readonly Func<Window?>? _windowProvider;
        private Func<ObjectPath, Task>? _closePortalRequestAsync;
        private bool _dbusConnected;
        private long _dbusGeneration;
        private bool _disposed;
        private Application? _gtkInhibitApp;
        private bool _gtkInhibitAttempted;
        private uint _gtkInhibitCookie;
        private Window? _gtkInhibitWindow;
        private GObject.SignalHandler<Gtk.Widget>? _gtkWindowDestroyHandler;
        private Func<string, uint, string, Task<PortalInhibitAttemptResult>>? _inhibitPortalAsync;
        private Func<string, string, Task<uint>>? _inhibitScreenSaverAsync;
        private bool _isPlaying;
        private bool _portalAvailable = true;
        private ObjectPath? _portalInhibitRequest;
        private long _requestTokenCounter;
        private bool _screenSaverAvailable = true;
        private uint? _screenSaverCookie;
        private Func<uint, Task>? _unInhibitScreenSaverAsync;

        public DesktopIdleInhibitor(Func<Window?>? windowProvider = null, IUiDispatcher? dispatcher = null)
        {
            _windowProvider = windowProvider;
            _dispatcher = dispatcher;
        }

        internal DesktopIdleInhibitor(
            Func<string, uint, string, Task<PortalInhibitAttemptResult>> inhibitPortalAsync,
            Func<ObjectPath, Task> closePortalRequestAsync,
            Func<string, string, Task<uint>> inhibitScreenSaverAsync,
            Func<uint, Task> unInhibitScreenSaverAsync,
            Action<bool>? overrideGtkSync = null)
        {
            _overrideGtkSync = overrideGtkSync;
            AttachDBusHandlers(inhibitPortalAsync, closePortalRequestAsync, inhibitScreenSaverAsync,
                unInhibitScreenSaverAsync);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _isPlaying = false;
                _dbusGeneration++;
                _dbusConnected = false;
                _portalInhibitRequest = null;
                _screenSaverCookie = null;
            }

            SyncGtkInhibit(false);
        }

        public void SetPlaying(bool isPlaying)
        {
            bool runGtkSync;
            bool runDbusSync;
            lock (_gate)
            {
                if (_disposed) return;

                var changed = _isPlaying != isPlaying;
                _isPlaying = isPlaying;
                if (!isPlaying)
                    _gtkInhibitAttempted = false;

                runGtkSync = changed || (isPlaying && !_gtkInhibitAttempted);
                var hasDbusInhibit = _portalInhibitRequest is not null || _screenSaverCookie is not null;
                var canAcquireDbus = _portalAvailable || _screenSaverAvailable;
                runDbusSync = _dbusConnected &&
                              (changed || (isPlaying && !hasDbusInhibit && canAcquireDbus) ||
                               (!isPlaying && hasDbusInhibit));
            }

            if (runGtkSync)
                SyncGtkInhibit(isPlaying);
            if (runDbusSync)
                SyncDbusAsync().FireAndForget(Logger);
        }

        public void AttachDBusConnection(DBusConnection connection)
        {
            AttachDBusHandlers(
                (token, flags, reason) => InhibitViaPortalAsync(connection, token, flags, reason),
                request => ClosePortalRequestAsync(connection, request),
                (appName, reason) => InhibitViaScreenSaverAsync(connection, appName, reason),
                cookie => UnInhibitViaScreenSaverAsync(connection, cookie));
        }

        public void DetachDBusConnection()
        {
            lock (_gate)
            {
                _dbusGeneration++;
                _dbusConnected = false;
                _inhibitPortalAsync = null;
                _closePortalRequestAsync = null;
                _inhibitScreenSaverAsync = null;
                _unInhibitScreenSaverAsync = null;
                _portalInhibitRequest = null;
                _screenSaverCookie = null;
            }
        }

        private void AttachDBusHandlers(
            Func<string, uint, string, Task<PortalInhibitAttemptResult>> inhibitPortalAsync,
            Func<ObjectPath, Task> closePortalRequestAsync,
            Func<string, string, Task<uint>> inhibitScreenSaverAsync,
            Func<uint, Task> unInhibitScreenSaverAsync)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _dbusGeneration++;
                _dbusConnected = true;
                _portalAvailable = true;
                _screenSaverAvailable = true;
                _portalInhibitRequest = null;
                _screenSaverCookie = null;
                _inhibitPortalAsync = inhibitPortalAsync;
                _closePortalRequestAsync = closePortalRequestAsync;
                _inhibitScreenSaverAsync = inhibitScreenSaverAsync;
                _unInhibitScreenSaverAsync = unInhibitScreenSaverAsync;
            }
        }

        public async Task SyncDbusAsync()
        {
            await _dbusGate.WaitAsync().ConfigureAwait(false);
            try
            {
                long generation;
                bool connected;
                bool shouldInhibit;
                ObjectPath? request;
                uint? cookie;
                bool portalAvailable;
                Func<string, uint, string, Task<PortalInhibitAttemptResult>>? inhibitPortalAsync;
                Func<ObjectPath, Task>? closePortalRequestAsync;
                Func<string, string, Task<uint>>? inhibitScreenSaverAsync;
                Func<uint, Task>? unInhibitScreenSaverAsync;

                lock (_gate)
                {
                    if (_disposed) return;

                    generation = _dbusGeneration;
                    connected = _dbusConnected;
                    shouldInhibit = _isPlaying;
                    request = _portalInhibitRequest;
                    cookie = _screenSaverCookie;
                    portalAvailable = _portalAvailable;
                    inhibitPortalAsync = _inhibitPortalAsync;
                    closePortalRequestAsync = _closePortalRequestAsync;
                    inhibitScreenSaverAsync = _inhibitScreenSaverAsync;
                    unInhibitScreenSaverAsync = _unInhibitScreenSaverAsync;
                }

                if (!connected || inhibitPortalAsync is null || closePortalRequestAsync is null ||
                    inhibitScreenSaverAsync is null || unInhibitScreenSaverAsync is null)
                    return;

                var hasActiveDbusInhibit = request is not null || cookie is not null;
                if (shouldInhibit == hasActiveDbusInhibit)
                    return;

                if (shouldInhibit)
                {
                    if (portalAvailable)
                        try
                        {
                            var token = $"silverscreen_{Interlocked.Increment(ref _requestTokenCounter)}";
                            var result = await inhibitPortalAsync(token, PortalIdleInhibitFlag, InhibitReason)
                                .ConfigureAwait(false);
                            if (result.Accepted)
                            {
                                var releaseImmediately = false;
                                lock (_gate)
                                {
                                    if (_disposed || _dbusGeneration != generation || !_isPlaying)
                                        releaseImmediately = true;
                                    else
                                        _portalInhibitRequest = result.Handle;
                                }

                                if (!releaseImmediately) return;
                                bool sameGeneration;
                                lock (_gate)
                                {
                                    sameGeneration = _dbusGeneration == generation;
                                }

                                if (sameGeneration)
                                    await closePortalRequestAsync(result.Handle).ConfigureAwait(false);

                                return;
                            }

                            lock (_gate)
                            {
                                if (_dbusGeneration == generation)
                                    _portalAvailable = false;
                            }
                        }
                        catch (Exception exception)
                        {
                            lock (_gate)
                            {
                                if (_dbusGeneration == generation)
                                    _portalAvailable = false;
                            }

                            Logger.Warning(exception, "Could not inhibit desktop idle lock through the portal");
                        }

                    lock (_gate)
                    {
                        if (_disposed || _dbusGeneration != generation || !_isPlaying || !_screenSaverAvailable)
                            return;
                    }

                    try
                    {
                        var newCookie =
                            await inhibitScreenSaverAsync(ApplicationMetadata.ApplicationName, InhibitReason)
                                .ConfigureAwait(false);
                        var releaseImmediately = false;
                        lock (_gate)
                        {
                            if (_disposed || _dbusGeneration != generation || !_isPlaying)
                                releaseImmediately = true;
                            else
                                _screenSaverCookie = newCookie;
                        }

                        if (releaseImmediately)
                        {
                            bool sameGeneration;
                            lock (_gate)
                            {
                                sameGeneration = _dbusGeneration == generation;
                            }

                            if (sameGeneration)
                                await unInhibitScreenSaverAsync(newCookie).ConfigureAwait(false);
                        }
                    }
                    catch (Exception exception)
                    {
                        lock (_gate)
                        {
                            if (_dbusGeneration == generation)
                                _screenSaverAvailable = false;
                        }

                        Logger.Warning(exception, "Could not inhibit desktop idle lock through ScreenSaver D-Bus");
                    }
                }
                else
                {
                    if (request is { } activeHandle)
                    {
                        lock (_gate)
                        {
                            if (_dbusGeneration == generation)
                                _portalInhibitRequest = null;
                        }

                        await closePortalRequestAsync(activeHandle).ConfigureAwait(false);
                    }

                    if (cookie is { } activeCookie)
                    {
                        lock (_gate)
                        {
                            if (_dbusGeneration == generation)
                                _screenSaverCookie = null;
                        }

                        await unInhibitScreenSaverAsync(activeCookie).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _dbusGate.Release();
            }
        }

        private void SyncGtkInhibit(bool shouldInhibit)
        {
            if (_overrideGtkSync is not null)
            {
                _overrideGtkSync(shouldInhibit);
                return;
            }

            if (_windowProvider is null)
                return;

            if (_dispatcher is not null)
            {
                if (_dispatcher.CheckAccess())
                    Work();
                else
                    try
                    {
                        _dispatcher.Post(Work);
                    }
                    catch (InvalidOperationException)
                    {
                        // UI dispatcher stopping during application shutdown.
                    }
            }
            else
            {
                Functions.IdleAdd(0, () =>
                {
                    Work();
                    return false;
                });
            }

            return;

            void Work()
            {
                bool desired;
                lock (_gate)
                {
                    desired = !_disposed && _isPlaying;
                    if (!desired) _gtkInhibitAttempted = false;
                }

                if (desired)
                {
                    if (_gtkInhibitCookie != 0) return;

                    lock (_gate)
                    {
                        if (_gtkInhibitAttempted) return;
                    }

                    var window = _windowProvider();
                    if (window?.Application is not { } app) return;

                    lock (_gate)
                    {
                        if (_disposed || !_isPlaying) return;
                        _gtkInhibitAttempted = true;
                    }

                    try
                    {
                        var cookie = app.Inhibit(window, ApplicationInhibitFlags.Idle, InhibitReason);
                        if (cookie == 0)
                        {
                            Logger.Debug("GTK idle inhibition returned cookie 0");
                            return;
                        }

                        bool keepCookie;
                        lock (_gate)
                        {
                            keepCookie = !_disposed && _isPlaying;
                        }

                        if (keepCookie)
                        {
                            _gtkInhibitCookie = cookie;
                            _gtkInhibitApp = app;
                            _gtkInhibitWindow = window;
                            GObject.SignalHandler<Gtk.Widget> onDestroy = (_, _) =>
                            {
                                lock (_gate)
                                {
                                    _gtkInhibitAttempted = false;
                                }

                                ClearGtkInhibitState();
                            };
                            _gtkWindowDestroyHandler = onDestroy;
                            window.OnDestroy += onDestroy;
                        }
                        else
                        {
                            app.Uninhibit(cookie);
                        }
                    }
                    catch (Exception exception)
                    {
                        Logger.Warning(exception, "Could not inhibit desktop idle lock through GTK Application");
                    }
                }
                else if (_gtkInhibitCookie != 0)
                {
                    var cookie = _gtkInhibitCookie;
                    var app = _gtkInhibitApp;
                    ClearGtkInhibitState();
                    try
                    {
                        app?.Uninhibit(cookie);
                    }
                    catch (Exception exception)
                    {
                        Logger.Warning(exception, "Could not release GTK Application idle inhibition");
                    }
                }
            }
        }

        private void ClearGtkInhibitState()
        {
            var window = _gtkInhibitWindow;
            var handler = _gtkWindowDestroyHandler;
            _gtkInhibitWindow = null;
            _gtkWindowDestroyHandler = null;
            _gtkInhibitCookie = 0;
            _gtkInhibitApp = null;

            if (window is not null && handler is not null)
                window.OnDestroy -= handler;
        }

        private static async Task<PortalInhibitAttemptResult> InhibitViaPortalAsync(
            DBusConnection connection,
            string token,
            uint flags,
            string reason)
        {
            var portalService = new DBusService(connection, PortalServiceName);
            var options = new Dictionary<string, VariantValue>
            {
                ["reason"] = reason,
                ["handle_token"] = token
            };

            var expectedPath = TryBuildPortalRequestPath(connection.UniqueName, token);
            TaskCompletionSource<uint>? responseTcs = null;
            IDisposable? responseSubscription = null;

            if (expectedPath is { } requestPath)
            {
                responseTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
                var requestProxy = portalService.CreateRequest(requestPath);
                responseSubscription = await requestProxy.WatchResponseAsync(
                    args => responseTcs.TrySetResult(args.Response),
                    false).ConfigureAwait(false);
            }

            try
            {
                var portal = portalService.CreateInhibit(PortalObjectPath);
                var handle = await portal.InhibitAsync(string.Empty, flags, options).ConfigureAwait(false);

                if (responseTcs is null || handle != expectedPath) return new PortalInhibitAttemptResult(true, handle);
                using var timeoutCts = new CancellationTokenSource(PortalResponseTimeout);
                try
                {
                    var responseCode = await responseTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    if (responseCode != 0)
                    {
                        Logger.Warning(
                            "Portal idle-inhibit request was rejected with response code {ResponseCode}; falling back to ScreenSaver",
                            responseCode);
                        return new PortalInhibitAttemptResult(false, default);
                    }
                }
                catch (OperationCanceledException)
                {
                    Logger.Debug(
                        "Timed out waiting for portal idle-inhibit response at {Path}; assuming request handle is active",
                        handle);
                }

                return new PortalInhibitAttemptResult(true, handle);
            }
            finally
            {
                responseSubscription?.Dispose();
            }
        }

        private static async Task ClosePortalRequestAsync(DBusConnection connection, ObjectPath request)
        {
            try
            {
                var portalRequest = new DBusService(connection, PortalServiceName).CreateRequest(request);
                await portalRequest.CloseAsync().ConfigureAwait(false);
            }
            catch (DBusErrorReplyException exception) when (IsObjectNotFound(exception))
            {
                Logger.Debug("Portal idle-inhibit request at {Path} was already released or removed", request);
            }
            catch (Exception exception)
            {
                Logger.Warning(exception, "Could not release the portal idle-inhibit request");
            }
        }

        private static Task<uint> InhibitViaScreenSaverAsync(DBusConnection connection, string appName, string reason)
        {
            var screenSaver =
                new DBusService(connection, ScreenSaverServiceName).CreateScreenSaver(ScreenSaverObjectPath);
            return screenSaver.InhibitAsync(appName, reason);
        }

        private static async Task UnInhibitViaScreenSaverAsync(DBusConnection connection, uint cookie)
        {
            try
            {
                var screenSaver = new DBusService(connection, ScreenSaverServiceName)
                    .CreateScreenSaver(ScreenSaverObjectPath);
                await screenSaver.UnInhibitAsync(cookie).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Logger.Warning(exception, "Could not release the ScreenSaver idle-inhibit cookie");
            }
        }
    }

    private sealed class MprisHandler(DesktopMediaIntegration owner, DBusConnection connection) : DBusHandler(
            connection,
            MprisObjectPath, false),
        IMediaPlayer2Handler, IMediaPlayer2Properties,
        IPlayerHandler, IPlayerProperties, IDisposable
    {
        public void Dispose()
        {
        }

        ValueTask IMediaPlayer2Handler.RaiseAsync()
        {
            owner.Raise();
            return default;
        }

        ValueTask IMediaPlayer2Handler.QuitAsync()
        {
            return default;
        }

        ValueTask IMediaPlayer2Handler.HandleGetPropertyAsync(IMediaPlayer2Handler.GetPropertyContext context)
        {
            return context.Handle(this);
        }

        ValueTask IMediaPlayer2Handler.HandleGetAllPropertiesAsync(IMediaPlayer2Handler.GetAllPropertiesContext context)
        {
            return context.Handle(this);
        }

        bool IMediaPlayer2Properties.CanQuit => false;
        bool IMediaPlayer2Properties.CanRaise => true;
        bool IMediaPlayer2Properties.HasTrackList => false;
        string IMediaPlayer2Properties.Identity => ApplicationMetadata.ApplicationName;
        string IMediaPlayer2Properties.DesktopEntry => ApplicationMetadata.ApplicationId;
        string[] IMediaPlayer2Properties.SupportedUriSchemes => ["http", "https"];
        string[] IMediaPlayer2Properties.SupportedMimeTypes => ["video/mp4", "video/webm"];

        ValueTask IPlayerHandler.NextAsync()
        {
            owner.GetController()?.NextVideo();
            return default;
        }

        ValueTask IPlayerHandler.PreviousAsync()
        {
            owner.GetController()?.PreviousVideo();
            return default;
        }

        ValueTask IPlayerHandler.PauseAsync()
        {
            owner.GetController()?.SetPaused(true);
            return default;
        }

        ValueTask IPlayerHandler.PlayPauseAsync()
        {
            owner.GetController()?.TogglePause();
            return default;
        }

        ValueTask IPlayerHandler.StopAsync()
        {
            owner.GetController()?.Stop();
            return default;
        }

        ValueTask IPlayerHandler.PlayAsync()
        {
            owner.GetController()?.SetPaused(false);
            return default;
        }

        ValueTask IPlayerHandler.SeekAsync(long offset)
        {
            owner.GetController()?.SeekRelative(offset / 1_000_000d);
            return default;
        }

        ValueTask IPlayerHandler.SetPositionAsync(ObjectPath trackId, long position)
        {
            var snapshot = owner.GetSnapshot();
            if (trackId == snapshot.TrackId)
                owner.GetController()?.SeekAbsolute(Math.Max(0, position) / 1_000_000d);
            return default;
        }


        ValueTask IPlayerHandler.HandleGetPropertyAsync(IPlayerHandler.GetPropertyContext context)
        {
            return context.Handle(this);
        }

        ValueTask IPlayerHandler.HandleGetAllPropertiesAsync(IPlayerHandler.GetAllPropertiesContext context)
        {
            return context.Handle(this);
        }

        ValueTask IPlayerHandler.HandleSetPropertyAsync(IPlayerHandler.SetPropertyContext context)
        {
            return context.Handle(this);
        }

        string IPlayerProperties.PlaybackStatus => owner.GetSnapshot().PlaybackStatus;
        string IPlayerProperties.LoopStatus => "None";

        double IPlayerProperties.Rate
        {
            get => owner.GetSnapshot().Rate;
            set => owner.GetController()?.SetSpeed(Math.Clamp(value, 0.25, 4));
        }

        bool IPlayerProperties.Shuffle => false;
        Dictionary<string, VariantValue> IPlayerProperties.Metadata => owner.GetSnapshot().Metadata;

        double IPlayerProperties.Volume
        {
            get => owner.GetSnapshot().Volume;
            set => owner.GetController()?.SetVolume(Math.Clamp(value, 0, 1) * 100);
        }

        long IPlayerProperties.Position => owner.GetSnapshot().PositionMicroseconds;
        double IPlayerProperties.MinimumRate => 0.25;
        double IPlayerProperties.MaximumRate => 4;
        bool IPlayerProperties.CanGoNext => owner.GetSnapshot().CanGoNext;
        bool IPlayerProperties.CanGoPrevious => owner.GetSnapshot().CanGoPrevious;
        bool IPlayerProperties.CanPlay => owner.GetSnapshot().CanPlay;
        bool IPlayerProperties.CanPause => owner.GetSnapshot().CanPause;
        bool IPlayerProperties.CanSeek => owner.GetSnapshot().CanSeek;
        bool IPlayerProperties.CanControl => true;

        public void PublishInitialState()
        {
            var snapshot = owner.GetSnapshot();
            PublishChanges(DesktopPlaybackSnapshot.Stopped, snapshot);
        }

        public void PublishChanges(DesktopPlaybackSnapshot previous, DesktopPlaybackSnapshot current)
        {
            try
            {
                var prevDuration = previous.Duration != TimeSpan.Zero
                    ? previous.Duration
                    : previous.Metadata.TryGetValue("mpris:length", out var pl)
                        ? TimeSpan.FromTicks(pl.GetInt64() * 10)
                        : TimeSpan.Zero;
                var currDuration = current.Duration != TimeSpan.Zero
                    ? current.Duration
                    : current.Metadata.TryGetValue("mpris:length", out var cl)
                        ? TimeSpan.FromTicks(cl.GetInt64() * 10)
                        : TimeSpan.Zero;
                var durationChangedFromZero = prevDuration == TimeSpan.Zero && currDuration > TimeSpan.Zero;

                var prevTitle = !string.IsNullOrEmpty(previous.Title)
                    ? previous.Title
                    : previous.Metadata.TryGetValue("xesam:title", out var pt)
                        ? pt.GetString()
                        : string.Empty;
                var currTitle = !string.IsNullOrEmpty(current.Title)
                    ? current.Title
                    : current.Metadata.TryGetValue("xesam:title", out var ct)
                        ? ct.GetString()
                        : string.Empty;
                var titleChanged = !string.Equals(prevTitle, currTitle, StringComparison.Ordinal);

                if (!Equals(previous.TrackId, current.TrackId) || durationChangedFromZero || titleChanged)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.Metadata);
                if (previous.PlaybackStatus != current.PlaybackStatus)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.PlaybackStatus);
                if (Math.Abs(previous.Volume - current.Volume) > 0.01)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.Volume);
                if (Math.Abs(previous.Rate - current.Rate) > 0.1)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.Rate);
                if (previous.CanSeek != current.CanSeek)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.CanSeek);
                if (previous.CanGoNext != current.CanGoNext)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.CanGoNext);
                if (previous.CanGoPrevious != current.CanGoPrevious)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.CanGoPrevious);
                if (previous.CanPlay != current.CanPlay)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.CanPlay);
                if (previous.CanPause != current.CanPause)
                    Connection.EmitPropertyChanged(MprisObjectPath, this, PlayerProperty.CanPause);

                if (TryGetSeekedPosition(previous, current, out var seekedPosition))
                    Connection.EmitSeeked(MprisObjectPath, seekedPosition);
            }
            catch (Exception exception)
            {
                Logger.Warning(exception, "Failed to publish an MPRIS state update");
            }
        }
    }

    internal sealed record DesktopPlaybackSnapshot(
        bool HasMedia,
        bool IsPlaying,
        string PlaybackStatus,
        long PositionMicroseconds,
        double Volume,
        double Rate,
        bool CanSeek,
        bool CanGoNext,
        bool CanGoPrevious,
        bool CanPlay,
        bool CanPause,
        ObjectPath TrackId,
        Dictionary<string, VariantValue> Metadata,
        long Timestamp = 0,
        TimeSpan Duration = default,
        string Title = "")
    {
        public static DesktopPlaybackSnapshot Stopped { get; } = new(false, false, "Stopped", 0, 1, 1, false,
            false, false, false, false, new ObjectPath("/org/mpris/MediaPlayer2/Track/none"), []);

        public static DesktopPlaybackSnapshot Create(PlaybackRequest? request, int playlistIndex, MpvState state)
        {
            if (!state.HasMedia || request is null || playlistIndex < 0 ||
                playlistIndex >= request.Videos.Length)
                return Stopped with
                {
                    Volume = state.IsMuted ? 0.0 : Math.Clamp(state.Volume / 100, 0, 1), Rate = state.Speed
                };

            var video = request.Videos[playlistIndex];
            var trackId =
                new ObjectPath(
                    $"/org/mpris/MediaPlayer2/Track/{Convert.ToHexString(Encoding.UTF8.GetBytes(video.Id))}");
            var duration = state.Duration == TimeSpan.Zero ? video.Duration : state.Duration;
            var metadata = new Dictionary<string, VariantValue>
            {
                ["mpris:trackid"] = trackId,
                ["xesam:title"] = video.Title,
                ["xesam:artist"] = VariantValue.Array(new[] { video.ChannelName }),
                ["mpris:artUrl"] = video.ThumbnailUrl,
                ["xesam:url"] = video.WatchUrl ?? PlaybackRequest.BuildWatchUrl(video.Id) ?? string.Empty
            };
            if (duration > TimeSpan.Zero)
                metadata["mpris:length"] = duration.Ticks / 10;

            return new DesktopPlaybackSnapshot(true, !state.IsPaused, state.IsPaused ? "Paused" : "Playing",
                state.Position.Ticks / 10, state.IsMuted ? 0.0 : Math.Clamp(state.Volume / 100, 0, 1), state.Speed,
                state.IsSeekable,
                playlistIndex < request.Videos.Length - 1, playlistIndex > 0, true, true, trackId,
                metadata, Stopwatch.GetTimestamp(), duration, video.Title);
        }
    }
}