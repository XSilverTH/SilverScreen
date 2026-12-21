using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SilverScreen.Core.Common;

namespace SilverScreen.Infrastructure.Player;

internal enum LibMpvFormat
{
    None = 0,
    String = 1,
    Flag = 3,
    Int64 = 4,
    Double = 5
}

internal enum LibMpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    VideoReconfig = 17,
    PlaybackRestart = 21,
    PropertyChange = 22
}

internal enum LibMpvLogLevel
{
    None = 0,
    Fatal = 10,
    Error = 20,
    Warn = 30,
    Info = 40,
    V = 50,
    Debug = 60,
    Trace = 70
}

internal enum LibMpvEndFileReason
{
    Eof = 0,
    Stop = 2,
    Quit = 3,
    Error = 4,
    Redirect = 5
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvEvent(int eventId, int error, ulong replyUserdata, nint data)
{
    public readonly int EventId = eventId;
    public readonly int Error = error;
    public readonly ulong ReplyUserdata = replyUserdata;
    public readonly nint Data = data;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvEventProperty(nint name, LibMpvFormat format, nint data)
{
    public readonly nint Name = name;
    public readonly LibMpvFormat Format = format;
    public readonly nint Data = data;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvEventStartFile(long playlistEntryId)
{
    public readonly long PlaylistEntryId = playlistEntryId;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvEventEndFile(
    LibMpvEndFileReason reason,
    int error,
    long playlistEntryId,
    long playlistInsertId,
    int playlistInsertEntries)
{
    public readonly LibMpvEndFileReason Reason = reason;
    public readonly int Error = error;
    public readonly long PlaylistEntryId = playlistEntryId;
    public readonly long PlaylistInsertId = playlistInsertId;
    public readonly int PlaylistInsertEntries = playlistInsertEntries;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvRenderParam(int type, nint data)
{
    public readonly int Type = type;
    public readonly nint Data = data;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvOpenGlInitParams(nint getProcAddress, nint getProcAddressContext)
{
    public readonly nint GetProcAddress = getProcAddress;
    public readonly nint GetProcAddressContext = getProcAddressContext;
}

[Flags]
internal enum LibMpvRenderFrameInfoFlags : ulong
{
    None = 0,
    Present = 1UL << 0,
    Redraw = 1UL << 1,
    Repeat = 1UL << 2,
    BlockVsync = 1UL << 3
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvRenderFrameInfo(LibMpvRenderFrameInfoFlags flags, long targetTime)
{
    public readonly LibMpvRenderFrameInfoFlags Flags = flags;
    public readonly long TargetTime = targetTime;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvOpenGlFbo(int fbo, int width, int height, int internalFormat)
{
    public readonly int Fbo = fbo;
    public readonly int Width = width;
    public readonly int Height = height;
    public readonly int InternalFormat = internalFormat;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct LibMpvEventLogMessage(nint prefix, nint level, nint text, LibMpvLogLevel logLevel)
{
    public readonly nint Prefix = prefix;
    public readonly nint Level = level;
    public readonly nint Text = text;
    public readonly LibMpvLogLevel LogLevel = logLevel;
}

internal interface ILibMpvNativeApi : IDisposable
{
    bool IsAvailable { get; }
    string? AvailabilityError { get; }
    nint Create();
    int SetOptionString(nint handle, string name, string value);
    int Initialize(nint handle);
    int ObserveProperty(nint handle, ulong replyUserdata, string name, LibMpvFormat format);
    int SetPropertyString(nint handle, string name, string value);
    int SetPropertyDouble(nint handle, string name, double value);
    int SetPropertyFlag(nint handle, string name, bool value);
    int SetPropertyInt64(nint handle, string name, long value);
    string? GetPropertyString(nint handle, string name);
    int Command(nint handle, params string[] arguments);
    LibMpvEvent WaitEvent(nint handle, double timeout);
    void Wakeup(nint handle);
    string ErrorString(int error);
    int RequestLogMessages(nint handle, string minLevel);
    int CreateRenderContext(out nint context, nint handle);
    void SetRenderUpdateCallback(nint context, nint callback, nint callbackData);
    bool TryGetNextFrameInfo(nint context, out LibMpvRenderFrameInfo info);
    long GetTimeUs(nint handle);
    bool TryGetTimeNs(nint handle, out long timeNs);
    int GetFramebufferBinding();
    void ClearFramebuffer();
    int Render(nint context, int framebuffer, int width, int height);
    void FreeRenderContext(nint context);
    void Destroy(nint handle);
}

internal sealed unsafe partial class LibMpvNative : ILibMpvNativeApi
{
    private const nuint MinimumClientApiVersion = 0x1006C;
    private const string MinimumVersionError = "libmpv client API 1.108 or newer is required.";
    private static readonly string[] MpvLibraryNames = ["libmpv.so.2", "libmpv.so.1", "libmpv.so"];
    private static readonly string[] EpoxyLibraryNames = ["libepoxy.so.0", "libepoxy.so"];
    private static readonly Lock AvailabilityCacheLock = new();
    private static string? _cachedAvailabilityLdPath;
    private static bool? _cachedAvailabilityResult;
    private static LibMpvNative? _currentForOpenGl;

    private static readonly string[] StandardSearchDirs =
    [
        "/usr/lib",
        "/usr/lib64",
        "/usr/lib/x86_64-linux-gnu",
        "/usr/local/lib",
        "/app/lib"
    ];

    private readonly delegate* unmanaged[Cdecl]<nint, byte**, int> _command;
    private readonly delegate* unmanaged[Cdecl]<nint> _create;
    private readonly delegate* unmanaged[Cdecl]<nint*, nint, LibMpvRenderParam*, int> _createRenderContext;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _destroy;
    private readonly delegate* unmanaged[Cdecl]<byte*, nint> _eglGetProcAddress;
    private readonly delegate* unmanaged[Cdecl]<int, byte*> _errorString;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _free;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _freeRenderContext;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*> _getPropertyString;
    private readonly delegate* unmanaged[Cdecl]<nint, LibMpvRenderParam, int> _getRenderContextInfo;
    private readonly delegate* unmanaged[Cdecl]<nint, long> _getTimeNs;
    private readonly delegate* unmanaged[Cdecl]<nint, long> _getTimeUs;
    private readonly delegate* unmanaged[Cdecl]<byte*, nint> _glxGetProcAddress;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _initialize;
    private readonly delegate* unmanaged[Cdecl]<nint, ulong, byte*, LibMpvFormat, int> _observeProperty;
    private readonly delegate* unmanaged[Cdecl]<nint, LibMpvRenderParam*, int> _render;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int> _requestLogMessages;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*, int> _setOptionString;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, LibMpvFormat, void*, int> _setProperty;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*, int> _setPropertyString;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, void> _setRenderUpdateCallback;
    private readonly delegate* unmanaged[Cdecl]<nint, double, LibMpvEvent*> _waitEvent;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _wakeup;
    private nint _epoxyLibrary;
    private delegate* unmanaged[Cdecl]<uint, void> _glClear;
    private delegate* unmanaged[Cdecl]<float, float, float, float, void> _glClearColor;
    private delegate* unmanaged[Cdecl]<uint, int*, void> _glGetIntegerv;
    private nint _mpvLibrary;

    public LibMpvNative()
    {
        EnsureMpvNumericLocale();
        if (!TryLoad(MpvLibraryNames, out _mpvLibrary))
        {
            AvailabilityError = "libmpv could not be loaded.";
            return;
        }

        if (!HasMinimumClientApiVersion(_mpvLibrary))
        {
            AvailabilityError = MinimumVersionError;
            Dispose();
            return;
        }

        if (!TryLoad(EpoxyLibraryNames, out _epoxyLibrary))
        {
            AvailabilityError = "libepoxy could not be loaded.";
            Dispose();
            return;
        }

        try
        {
            _create = (delegate* unmanaged[Cdecl]<nint>)GetExport("mpv_create");
            _setOptionString = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, int>)GetExport("mpv_set_option_string");
            _initialize = (delegate* unmanaged[Cdecl]<nint, int>)GetExport("mpv_initialize");
            _observeProperty =
                (delegate* unmanaged[Cdecl]<nint, ulong, byte*, LibMpvFormat, int>)GetExport("mpv_observe_property");
            _setProperty =
                (delegate* unmanaged[Cdecl]<nint, byte*, LibMpvFormat, void*, int>)GetExport("mpv_set_property");
            _setPropertyString =
                (delegate* unmanaged[Cdecl]<nint, byte*, byte*, int>)GetExport("mpv_set_property_string");
            _command = (delegate* unmanaged[Cdecl]<nint, byte**, int>)GetExport("mpv_command");
            _getPropertyString = (delegate* unmanaged[Cdecl]<nint, byte*, byte*>)GetExport("mpv_get_property_string");
            _waitEvent = (delegate* unmanaged[Cdecl]<nint, double, LibMpvEvent*>)GetExport("mpv_wait_event");
            _wakeup = (delegate* unmanaged[Cdecl]<nint, void>)GetExport("mpv_wakeup");
            _requestLogMessages = (delegate* unmanaged[Cdecl]<nint, byte*, int>)GetExport("mpv_request_log_messages");
            _free = (delegate* unmanaged[Cdecl]<nint, void>)GetExport("mpv_free");
            _errorString = (delegate* unmanaged[Cdecl]<int, byte*>)GetExport("mpv_error_string");
            _createRenderContext =
                (delegate* unmanaged[Cdecl]<nint*, nint, LibMpvRenderParam*, int>)GetExport(
                    "mpv_render_context_create");
            _setRenderUpdateCallback =
                (delegate* unmanaged[Cdecl]<nint, nint, nint, void>)GetExport("mpv_render_context_set_update_callback");
            _getRenderContextInfo =
                (delegate* unmanaged[Cdecl]<nint, LibMpvRenderParam, int>)GetExport("mpv_render_context_get_info");
            _getTimeUs = (delegate* unmanaged[Cdecl]<nint, long>)GetExport("mpv_get_time_us");
            if (NativeLibrary.TryGetExport(_mpvLibrary, "mpv_get_time_ns", out var getTimeNsExport))
                _getTimeNs = (delegate* unmanaged[Cdecl]<nint, long>)getTimeNsExport;
            _render = (delegate* unmanaged[Cdecl]<nint, LibMpvRenderParam*, int>)GetExport("mpv_render_context_render");
            _freeRenderContext = (delegate* unmanaged[Cdecl]<nint, void>)GetExport("mpv_render_context_free");
            _destroy = (delegate* unmanaged[Cdecl]<nint, void>)GetExport("mpv_terminate_destroy");
            _eglGetProcAddress = GetEpoxyResolver("epoxy_eglGetProcAddress");
            _glxGetProcAddress = GetEpoxyResolver("epoxy_glXGetProcAddress");
            _currentForOpenGl = this;
            fixed (byte* functionNamePointer = "glGetIntegerv\0"u8)
            {
                _glGetIntegerv =
                    (delegate* unmanaged[Cdecl]<uint, int*, void>)ResolveOpenGlProcAddress(functionNamePointer);
            }

            IsLoaded = true;
        }
        catch (Exception exception)
        {
            AvailabilityError = DiagnosticSanitizer.Sanitize(exception.Message);
            Dispose();
        }
    }

    private bool IsLoaded { get; }

    internal static Func<(int ParamType, nint DisplayHandle)>? NativeDisplayResolverOverride { get; set; }

    bool ILibMpvNativeApi.IsAvailable => IsLoaded;
    public string? AvailabilityError { get; }

    public nint Create()
    {
        return _create();
    }

    public int SetOptionString(nint handle, string name, string value)
    {
        var nativeName = Utf8(name);
        var nativeValue = Utf8(value);
        fixed (byte* namePointer = nativeName)
        fixed (byte* valuePointer = nativeValue)
        {
            return _setOptionString(handle, namePointer, valuePointer);
        }
    }

    public int Initialize(nint handle)
    {
        return _initialize(handle);
    }

    public int RequestLogMessages(nint handle, string minLevel)
    {
        var nativeMinLevel = Utf8(minLevel);
        fixed (byte* levelPointer = nativeMinLevel)
        {
            return _requestLogMessages(handle, levelPointer);
        }
    }


    public int ObserveProperty(nint handle, ulong replyUserdata, string name, LibMpvFormat format)
    {
        var nativeName = Utf8(name);
        fixed (byte* namePointer = nativeName)
        {
            return _observeProperty(handle, replyUserdata, namePointer, format);
        }
    }

    public int SetPropertyString(nint handle, string name, string value)
    {
        var nativeName = Utf8(name);
        var nativeValue = Utf8(value);
        fixed (byte* namePointer = nativeName)
        fixed (byte* valuePointer = nativeValue)
        {
            return _setPropertyString(handle, namePointer, valuePointer);
        }
    }

    public string? GetPropertyString(nint handle, string name)
    {
        var nativeName = Utf8(name);
        fixed (byte* namePointer = nativeName)
        {
            var value = _getPropertyString(handle, namePointer);
            if (value == null) return null;
            try
            {
                return Marshal.PtrToStringUTF8((nint)value);
            }
            finally
            {
                _free((nint)value);
            }
        }
    }

    public int SetPropertyDouble(nint handle, string name, double value)
    {
        var nativeName = Utf8(name);
        fixed (byte* namePointer = nativeName)
        {
            return _setProperty(handle, namePointer, LibMpvFormat.Double, &value);
        }
    }

    public int SetPropertyFlag(nint handle, string name, bool value)
    {
        var nativeName = Utf8(name);
        var nativeValue = value ? 1 : 0;
        fixed (byte* namePointer = nativeName)
        {
            return _setProperty(handle, namePointer, LibMpvFormat.Flag, &nativeValue);
        }
    }

    public int SetPropertyInt64(nint handle, string name, long value)
    {
        var nativeName = Utf8(name);
        fixed (byte* namePointer = nativeName)
        {
            return _setProperty(handle, namePointer, LibMpvFormat.Int64, &value);
        }
    }

    public int Command(nint handle, params string[] arguments)
    {
        var utf8 = arguments.Select(Utf8).ToArray();
        var pointers = stackalloc byte*[utf8.Length + 1];
        var pins = new GCHandle[utf8.Length];
        try
        {
            for (var index = 0; index < utf8.Length; index++)
            {
                pins[index] = GCHandle.Alloc(utf8[index], GCHandleType.Pinned);
                pointers[index] = (byte*)pins[index].AddrOfPinnedObject();
            }

            pointers[utf8.Length] = null;
            return _command(handle, pointers);
        }
        finally
        {
            foreach (var pin in pins)
                if (pin.IsAllocated)
                    pin.Free();
        }
    }

    public LibMpvEvent WaitEvent(nint handle, double timeout)
    {
        return *_waitEvent(handle, timeout);
    }

    public void Wakeup(nint handle)
    {
        _wakeup(handle);
    }

    public string ErrorString(int error)
    {
        return Marshal.PtrToStringUTF8((nint)_errorString(error)) ?? $"mpv error {error}";
    }

    public int CreateRenderContext(out nint context, nint handle)
    {
        var apiType = Utf8("opengl");
        fixed (byte* apiTypePointer = apiType)
        {
            var initParameters =
                new LibMpvOpenGlInitParams((nint)(delegate* unmanaged[Cdecl]<nint, byte*, nint>)&GetOpenGlProcAddress,
                    0);
            var parameters = stackalloc LibMpvRenderParam[4];
            nint nativeContext = 0;
            var paramCount = 0;
            parameters[paramCount++] = new LibMpvRenderParam(1, (nint)apiTypePointer);
            parameters[paramCount++] = new LibMpvRenderParam(2, (nint)(&initParameters));

            var (displayParamType, displayHandle) =
                NativeDisplayResolverOverride?.Invoke() ?? ResolveNativeDisplayParam();
            if (displayParamType != 0 && displayHandle != 0)
                parameters[paramCount++] = new LibMpvRenderParam(displayParamType, displayHandle);

            parameters[paramCount] = new LibMpvRenderParam(0, 0);
            var result = _createRenderContext(&nativeContext, handle, parameters);
            context = nativeContext;
            return result;
        }
    }

    public void SetRenderUpdateCallback(nint context, nint callback, nint callbackData)
    {
        _setRenderUpdateCallback(context, callback, callbackData);
    }

    public bool TryGetNextFrameInfo(nint context, out LibMpvRenderFrameInfo info)
    {
        info = default;
        if (context == 0 || _getRenderContextInfo == null)
            return false;

        LibMpvRenderFrameInfo nativeInfo = default;
        var param = new LibMpvRenderParam(11, (nint)(&nativeInfo));
        if (_getRenderContextInfo(context, param) < 0)
            return false;

        info = nativeInfo;
        return true;
    }

    public long GetTimeUs(nint handle)
    {
        return handle != 0 && _getTimeUs != null ? _getTimeUs(handle) : 0;
    }

    public bool TryGetTimeNs(nint handle, out long timeNs)
    {
        if (handle != 0 && _getTimeNs != null)
        {
            timeNs = _getTimeNs(handle);
            return true;
        }

        timeNs = 0;
        return false;
    }

    public int GetFramebufferBinding()
    {
        var function = _glGetIntegerv;
        if (function == null)
        {
            fixed (byte* functionNamePointer = "glGetIntegerv\0"u8)
            {
                function =
                    (delegate* unmanaged[Cdecl]<uint, int*, void>)ResolveOpenGlProcAddress(functionNamePointer);
            }

            if (function == null) throw new InvalidOperationException("libepoxy could not resolve glGetIntegerv.");
            _glGetIntegerv = function;
        }

        var framebuffer = 0;
        function(0x8CA6, &framebuffer);
        return framebuffer;
    }

    public void ClearFramebuffer()
    {
        var clearColor = _glClearColor;
        if (clearColor == null)
        {
            fixed (byte* functionNamePointer = "glClearColor\0"u8)
            {
                clearColor =
                    (delegate* unmanaged[Cdecl]<float, float, float, float, void>)ResolveOpenGlProcAddress(
                        functionNamePointer);
            }

            if (clearColor == null) throw new InvalidOperationException("libepoxy could not resolve glClearColor.");
            _glClearColor = clearColor;
        }

        var clear = _glClear;
        if (clear == null)
        {
            fixed (byte* functionNamePointer = "glClear\0"u8)
            {
                clear = (delegate* unmanaged[Cdecl]<uint, void>)ResolveOpenGlProcAddress(functionNamePointer);
            }

            if (clear == null) throw new InvalidOperationException("libepoxy could not resolve glClear.");
            _glClear = clear;
        }

        clearColor(0f, 0f, 0f, 1f);
        clear(0x00004000u);
    }

    public int Render(nint context, int framebuffer, int width, int height)
    {
        var fbo = new LibMpvOpenGlFbo(framebuffer, width, height, 0);
        var flipY = 1;
        var blockForTargetTime = 0;
        var parameters = stackalloc LibMpvRenderParam[4];
        parameters[0] = new LibMpvRenderParam(3, (nint)(&fbo));
        parameters[1] = new LibMpvRenderParam(4, (nint)(&flipY));
        parameters[2] = new LibMpvRenderParam(12, (nint)(&blockForTargetTime));
        parameters[3] = new LibMpvRenderParam(0, 0);
        return _render(context, parameters);
    }

    public void FreeRenderContext(nint context)
    {
        if (context != 0) _freeRenderContext(context);
    }

    public void Destroy(nint handle)
    {
        if (handle != 0) _destroy(handle);
    }

    public void Dispose()
    {
        if (ReferenceEquals(_currentForOpenGl, this)) _currentForOpenGl = null;
        _glClear = null;
        _glClearColor = null;
        _glGetIntegerv = null;
        if (_epoxyLibrary != 0)
        {
            NativeLibrary.Free(_epoxyLibrary);
            _epoxyLibrary = 0;
        }

        if (_mpvLibrary == 0) return;
        NativeLibrary.Free(_mpvLibrary);
        _mpvLibrary = 0;
    }

    internal static (int ParamType, nint DisplayHandle) ResolveNativeDisplayParam()
    {
        if (!OperatingSystem.IsLinux() || !NativeLibrary.TryLoad("libgtk-4.so.1", out var gtkLibrary)) return (0, 0);

        try
        {
            if (!NativeLibrary.TryLoad("libgobject-2.0.so.0", out var gobjectLibrary))
                return (0, 0);

            try
            {
                if (!NativeLibrary.TryGetExport(gtkLibrary, "gdk_display_get_default", out var getDefaultExport) ||
                    !NativeLibrary.TryGetExport(gobjectLibrary, "g_type_check_instance_is_a", out var checkTypeExport))
                    return (0, 0);

                var gdkDisplayGetDefault = (delegate* unmanaged[Cdecl]<nint>)getDefaultExport;
                var gTypeCheckInstanceIsA = (delegate* unmanaged[Cdecl]<nint, nuint, int>)checkTypeExport;

                var display = gdkDisplayGetDefault();
                if (display == 0) return (0, 0);

                // Wayland check: MPV_RENDER_PARAM_WL_DISPLAY = 9
                if (NativeLibrary.TryGetExport(gtkLibrary, "gdk_wayland_display_get_type", out var wlTypeExport) &&
                    NativeLibrary.TryGetExport(gtkLibrary, "gdk_wayland_display_get_wl_display", out var wlGetExport))
                {
                    var gdkWaylandDisplayGetType = (delegate* unmanaged[Cdecl]<nuint>)wlTypeExport;
                    var gdkWaylandDisplayGetWlDisplay = (delegate* unmanaged[Cdecl]<nint, nint>)wlGetExport;

                    var wlType = gdkWaylandDisplayGetType();
                    if (gTypeCheckInstanceIsA(display, wlType) != 0)
                    {
                        var wlDisplay = gdkWaylandDisplayGetWlDisplay(display);
                        if (wlDisplay != 0) return (9, wlDisplay);
                    }
                }

                // X11 check: MPV_RENDER_PARAM_X11_DISPLAY = 8
                if (!NativeLibrary.TryGetExport(gtkLibrary, "gdk_x11_display_get_type", out var x11TypeExport) ||
                    !NativeLibrary.TryGetExport(gtkLibrary, "gdk_x11_display_get_xdisplay", out var x11GetExport))
                    return (0, 0);

                var gdkX11DisplayGetType = (delegate* unmanaged[Cdecl]<nuint>)x11TypeExport;
                var gdkX11DisplayGetXDisplay = (delegate* unmanaged[Cdecl]<nint, nint>)x11GetExport;

                var x11Type = gdkX11DisplayGetType();
                if (gTypeCheckInstanceIsA(display, x11Type) == 0) return (0, 0);
                var x11Display = gdkX11DisplayGetXDisplay(display);
                if (x11Display != 0)
                    return (8, x11Display);

                return (0, 0);
            }
            finally
            {
                NativeLibrary.Free(gobjectLibrary);
            }
        }
        finally
        {
            NativeLibrary.Free(gtkLibrary);
        }
    }

    public static bool IsAvailable()
    {
        var ldPath = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? string.Empty;
        lock (AvailabilityCacheLock)
        {
            if (_cachedAvailabilityResult.HasValue &&
                string.Equals(_cachedAvailabilityLdPath, ldPath, StringComparison.Ordinal))
                return _cachedAvailabilityResult.Value;
        }

        var available = TryLoad(MpvLibraryNames, out var library);
        if (available)
        {
            available = HasMinimumClientApiVersion(library);
            NativeLibrary.Free(library);
        }

        lock (AvailabilityCacheLock)
        {
            _cachedAvailabilityLdPath = ldPath;
            _cachedAvailabilityResult = available;
        }

        return available;
    }

    private static bool HasMinimumClientApiVersion(nint library)
    {
        if (!NativeLibrary.TryGetExport(library, "mpv_client_api_version", out var export)) return false;
        var getVersion = (delegate* unmanaged[Cdecl]<nuint>)export;
        return getVersion() >= MinimumClientApiVersion;
    }

    private static bool ProbeLibraryFileExists(string[] names, string ldPath)
    {
        if (!OperatingSystem.IsLinux()) return false;
        foreach (var dir in StandardSearchDirs)
        foreach (var name in names)
            if (File.Exists(Path.Combine(dir, name)))
                return true;

        if (string.IsNullOrWhiteSpace(ldPath)) return false;
        foreach (var dir in ldPath.Split(':', StringSplitOptions.RemoveEmptyEntries))
        foreach (var name in names)
            if (File.Exists(Path.Combine(dir, name)))
                return true;

        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint GetOpenGlProcAddress(nint context, byte* name)
    {
        var native = _currentForOpenGl;
        return native?.ResolveOpenGlProcAddress(name) ?? 0;
    }

    private nint GetExport(string name)
    {
        return NativeLibrary.GetExport(_mpvLibrary, name);
    }

    private delegate* unmanaged[Cdecl]<byte*, nint> GetEpoxyResolver(string exportName)
    {
        if (!NativeLibrary.TryGetExport(_epoxyLibrary, exportName, out var export)) return null;
        return (delegate* unmanaged[Cdecl]<byte*, nint>)(*(nint*)export);
    }

    private nint ResolveOpenGlProcAddress(byte* name)
    {
        var address = _eglGetProcAddress == null ? 0 : _eglGetProcAddress(name);
        return address != 0 || _glxGetProcAddress == null ? address : _glxGetProcAddress(name);
    }

    private static void EnsureMpvNumericLocale()
    {
        const int lcNumeric = 1;
        if (SetLocale(lcNumeric, "C") == 0)
            throw new InvalidOperationException("libmpv requires the process LC_NUMERIC locale to be C.");
    }

    [LibraryImport("libc", EntryPoint = "setlocale", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint SetLocale(int category, string locale);

    private static bool TryLoad(IEnumerable<string> names, out nint library)
    {
        foreach (var name in names)
            if (NativeLibrary.TryLoad(name, out library))
                return true;

        library = 0;
        return false;
    }

    private static byte[] Utf8(string value)
    {
        return Encoding.UTF8.GetBytes(value + "\0");
    }
}