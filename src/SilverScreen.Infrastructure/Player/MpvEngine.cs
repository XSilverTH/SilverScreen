using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;

namespace SilverScreen.Infrastructure.Player;

/// <summary>
///     Lean, single-media libmpv engine managing native handle lifecycle, OpenGL rendering,
///     command/event pumps, entry-ID gating, and coalesced seeks/position updates.
/// </summary>
public sealed partial class MpvEngine : IMpvEngine
{
    private const double TimePosEmitDeltaSeconds = 0.20;
    private const double TimePosEmitIntervalMs = 150.0;
    private const double CacheTimeEmitDeltaSeconds = 0.50;
    private const double CacheTimeEmitIntervalMs = 250.0;
    private static readonly ILogger Logger = Log.ForContext<MpvEngine>();

    private static readonly (string Name, string Value)[] RequiredOptions =
    [
        ("config", "no"), ("ytdl", "no"), ("vo", "libmpv"), ("hwdec", "auto-safe"),
        ("volume-max", "100"), ("demuxer-max-bytes", "33554432"), ("demuxer-max-back-bytes", "16777216")
    ];

    private static readonly (string Name, string Value)[] OptionalOptions =
    [
        ("load-scripts", "no"), ("osc", "no"), ("osd-bar", "no"), ("sub-auto", "no"),
        ("audio-file-auto", "no"), ("curl-max-request-size", "10485760"),
        ("stream-lavf-o", "request_size=10485760"), ("ad-lavc-threads", "1")
    ];

    private static readonly (string Name, LibMpvFormat Format)[] ObservedProperties =
    [
        ("time-pos", LibMpvFormat.Double), ("duration", LibMpvFormat.Double), ("pause", LibMpvFormat.Flag),
        ("eof-reached", LibMpvFormat.Flag), ("volume", LibMpvFormat.Double), ("mute", LibMpvFormat.Flag),
        ("speed", LibMpvFormat.Double), ("seekable", LibMpvFormat.Flag), ("path", LibMpvFormat.String),
        ("sid", LibMpvFormat.Int64), ("aid", LibMpvFormat.Int64), ("track-list/count", LibMpvFormat.Int64),
        ("paused-for-cache", LibMpvFormat.Flag), ("cache-buffering-state", LibMpvFormat.Int64),
        ("demuxer-cache-time", LibMpvFormat.Double), ("hwdec-current", LibMpvFormat.String)
    ];

    private readonly bool _asyncDispose;

    private readonly Channel<Action> _commands = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private readonly List<(long VirtualId, MpvExternalSubtitle Subtitle)> _deferredSubtitles = [];
    private readonly List<ExternalAudioSlot> _externalAudioSlots = [];
    private readonly List<string> _ownedTempSubtitleFiles = [];
    private readonly Action<Action> _dispatch;
    private readonly Lock _gate = new();
    private readonly Lock _initLock = new();
    private readonly Lazy<ILibMpvNativeApi> _lazyNative;
    private readonly Lock _seekGate = new();
    private readonly Lock _subPosGate = new();
    private readonly IExternalSubtitlePreparer? _subtitlePreparer;

    private string? _availabilityError;
    private Task? _commandPump;
    private MpvMediaSource? _currentSource;
    private Task? _eventPump;
    private string? _ffmpegVersion;
    private nint _handle;
    private Task? _initTask;
    private bool _initialized;
    private bool _isAvailable = true;
    private long _lastCacheTimeEmitTimestamp;
    private TimeSpan _lastEmittedBufferedUntil;
    private TimeSpan _lastEmittedPosition;
    private string? _lastErrorMessage;
    private int? _lastHttpErrorStatus;
    private string? _lastReportedHwdec;
    private long _lastTimePosEmitTimestamp;
    private long _loadGeneration;
    private string? _mpvVersion;
    private MpvMediaSource? _pendingRendererResume;
    private (double Seconds, bool Exact)? _pendingSeek;
    private double? _pendingSubtitlePosition;
    private long? _playingEntryId;
    private nint _renderContext;
    private bool _seekQueued;
    private bool _subPosQueued;
    private double _lastAppliedSubtitlePosition = 100.0;
    private MpvState _state = MpvState.Idle;
    private long? _submittedEntryId;
    private long _submittedGeneration;
    private CancellationTokenSource? _subtitlePrepCts;
    private GCHandle _updateCallbackHandle;

    public MpvEngine(Action<Action> dispatch, IExternalSubtitlePreparer? subtitlePreparer = null)
        : this(new Lazy<ILibMpvNativeApi>(static () => new LibMpvNative()), dispatch, true, subtitlePreparer)
    {
    }

    internal MpvEngine(
        ILibMpvNativeApi native,
        Action<Action> dispatch,
        IExternalSubtitlePreparer? subtitlePreparer = null)
        : this(new Lazy<ILibMpvNativeApi>(() => native), dispatch, false, subtitlePreparer)
    {
    }

    private MpvEngine(
        Lazy<ILibMpvNativeApi> lazyNative,
        Action<Action> dispatch,
        bool lazy,
        IExternalSubtitlePreparer? subtitlePreparer)
    {
        _lazyNative = lazyNative ?? throw new ArgumentNullException(nameof(lazyNative));
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _subtitlePreparer = subtitlePreparer;
        _asyncDispose = lazy;
        if (!lazy)
            EnsureInitialized();
        else
            _ = EnsureInitializedAsync();
    }

    private ILibMpvNativeApi Native => _lazyNative.Value;
    private bool IsDisposing { get; set; }

    public bool IsInitialized => Volatile.Read(ref _initialized);

    public bool IsAvailable =>
        Volatile.Read(ref _initialized) ? _isAvailable :
        _lazyNative.IsValueCreated ? _lazyNative.Value.IsAvailable :
        LibMpvNative.IsAvailable();

    public string? AvailabilityError =>
        Volatile.Read(ref _initialized) ? _availabilityError :
        _lazyNative.IsValueCreated ? _lazyNative.Value.AvailabilityError :
        null;

    public Task EnsureInitializedAsync()
    {
        if (Volatile.Read(ref _initialized) || IsDisposing)
            return Task.CompletedTask;

        lock (_initLock)
        {
            if (_initialized || IsDisposing)
                return Task.CompletedTask;

            return _initTask ??= Task.Run(EnsureInitialized);
        }
    }

    public MpvState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public event EventHandler? RenderRequested;
    public event EventHandler<MpvState>? StateChanged;
    public event EventHandler<MpvMediaEndedEventArgs>? MediaEnded;
    public event EventHandler<string>? EngineError;
    public event EventHandler<TimeSpan>? StreamDelayDetected;

    public void Dispose()
    {
        if (IsDisposing) return;
        IsDisposing = true;

        nint renderContext;
        lock (_gate)
        {
            InvalidateLoadLocked();
            _pendingRendererResume = null;
            renderContext = _renderContext;
            _renderContext = 0;
        }

        if (renderContext != 0)
        {
            Native.SetRenderUpdateCallback(renderContext, 0, 0);
            Native.FreeRenderContext(renderContext);
        }

        if (_updateCallbackHandle.IsAllocated) _updateCallbackHandle.Free();

        if (_asyncDispose)
            _ = Task.Run(CompleteNativeTeardown);
        else
            CompleteNativeTeardown();
    }

    public unsafe void InitializeRenderer()
    {
        EnsureInitialized();
        if (!IsAvailable || IsDisposing) return;

        try
        {
            MpvMediaSource? resumeSource;
            lock (_gate)
            {
                if (_renderContext != 0) return;
                Check(Native.CreateRenderContext(out _renderContext, _handle));
                _updateCallbackHandle = GCHandle.Alloc(this);
                Native.SetRenderUpdateCallback(_renderContext,
                    (nint)(delegate* unmanaged[Cdecl]<nint, void>)&RenderUpdateCallback,
                    GCHandle.ToIntPtr(_updateCallbackHandle));

                resumeSource = _pendingRendererResume;
                _pendingRendererResume = null;
            }

            if (resumeSource is not null)
                Load(resumeSource);
        }
        catch (Exception exception)
        {
            PublishEngineError(exception.Message);
        }
    }

    public long? GetNextFrameDelayMicroseconds()
    {
        if (IsDisposing) return null;

        nint renderContext;
        nint handle;
        bool hasMedia;
        lock (_gate)
        {
            renderContext = _renderContext;
            handle = _handle;
            hasMedia = _state.HasMedia;
        }

        if (renderContext == 0 || handle == 0 || !hasMedia)
            return null;

        if (!Native.TryGetNextFrameInfo(renderContext, out var info))
            return null;

        if ((info.Flags & LibMpvRenderFrameInfoFlags.Present) == 0 ||
            (info.Flags & LibMpvRenderFrameInfoFlags.Redraw) != 0 ||
            info.TargetTime <= 0)
            return null;

        var nowUs = Native.GetTimeUs(handle);
        long? nowNs = Native.TryGetTimeNs(handle, out var currentNs) ? currentNs : null;
        return ComputeTargetDelayMicroseconds(info.TargetTime, nowUs, nowNs);
    }

    public void Render(int width, int height)
    {
        if (width <= 0 || height <= 0 || IsDisposing) return;

        nint renderContext;
        bool hasMedia;
        lock (_gate)
        {
            renderContext = _renderContext;
            hasMedia = _state.HasMedia;
        }

        if (renderContext == 0) return;

        try
        {
            if (!hasMedia)
            {
                Native.ClearFramebuffer();
                return;
            }

            Check(Native.Render(renderContext, Native.GetFramebufferBinding(), width, height));
        }
        catch (Exception exception)
        {
            PublishEngineError(exception.Message);
        }
    }

    public void ShutdownRenderer()
    {
        nint renderContext;
        lock (_gate)
        {
            if (_renderContext == 0) return;
            renderContext = _renderContext;
            _renderContext = 0;

            if (_state.HasMedia && _currentSource is not null)
            {
                var selectedSubLang = _state.SubtitleTracks.FirstOrDefault(static t => t.IsSelected)?.Language;
                var updatedSubs = selectedSubLang is not null && _currentSource.ExternalSubtitles is { Count: > 0 } subs
                    ?
                    [
                        .. subs.Select(s => s with
                        {
                            IsSelected = MpvTrackParser.SubtitleLanguageMatches(s.LanguageCode, selectedSubLang)
                        })
                    ]
                    : _currentSource.ExternalSubtitles;

                var selectedAudioTrack = _state.AudioTracks.FirstOrDefault(static t => t.IsSelected);
                var updatedAudioTracks = selectedAudioTrack is not null &&
                                         _currentSource.ExternalAudioTracks is { Count: > 0 } audioTracks
                    ? audioTracks
                        .Select(a => a with
                        {
                            IsSelected = string.Equals(a.TrackId, selectedAudioTrack.TrackId,
                                StringComparison.OrdinalIgnoreCase)
                        })
                        .ToArray()
                    : _currentSource.ExternalAudioTracks;
                var updatedAudioUri = updatedAudioTracks?.FirstOrDefault(static a => a.IsSelected)?.Url ??
                                      _currentSource.AudioUri;

                _pendingRendererResume = _currentSource with
                {
                    AudioUri = updatedAudioUri,
                    StartPosition = _state.Position,
                    StartPaused = _state.IsPaused,
                    RestoreVolume = _state.Volume,
                    RestoreSpeed = _state.Speed,
                    ExternalSubtitles = updatedSubs,
                    ExternalAudioTracks = updatedAudioTracks
                };
            }
        }

        SetPaused(true);
        Native.SetRenderUpdateCallback(renderContext, 0, 0);
        if (_updateCallbackHandle.IsAllocated) _updateCallbackHandle.Free();
        Native.FreeRenderContext(renderContext);
    }

    public void Load(MpvMediaSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureInitialized();

        long generation;
        lock (_gate)
        {
            if (IsDisposing || !IsAvailable) return;
            generation = ResetPlaybackStateLocked(source);
        }

        PublishState(generation);
        RequestRender();
        Enqueue(() => ApplySource(generation, source));
    }

    public void Stop()
    {
        lock (_seekGate)
        {
            _pendingSeek = null;
        }

        lock (_gate)
        {
            if (IsDisposing || !IsAvailable) return;
            ResetPlaybackStateLocked(null);
        }

        PublishState();
        RequestRender();
        if (_handle != 0)
            Enqueue(() =>
            {
                Check(Native.Command(_handle, "playlist-play-index", "none"));
                Check(Native.Command(_handle, "playlist-clear"));
                Check(Native.Command(_handle, "stop"));
                Check(Native.Command(_handle, "change-list", "audio-files", "clr", string.Empty));
            });
    }

    public void SetPaused(bool paused)
    {
        Enqueue(() => Check(Native.SetPropertyFlag(_handle, "pause", paused)));
    }

    public void TogglePause()
    {
        Enqueue(() => Check(Native.Command(_handle, "cycle", "pause")));
    }

    public void ToggleMute()
    {
        Enqueue(() => Check(Native.Command(_handle, "cycle", "mute")));
    }

    public void StepFrame(bool forward)
    {
        Enqueue(() => Check(Native.Command(_handle, forward ? "frame-step" : "frame-back-step")));
    }

    public void AdjustVolume(double delta)
    {
        Enqueue(() => Check(Native.Command(_handle, "add", "volume",
            delta.ToString(CultureInfo.InvariantCulture))));
    }

    public void SetVolume(double volume)
    {
        Enqueue(() => Check(Native.SetPropertyDouble(_handle, "volume", Math.Clamp(volume, 0, 100))));
    }

    public void SetSpeed(double speed)
    {
        Enqueue(() => Check(Native.SetPropertyDouble(_handle, "speed", Math.Clamp(speed, 0.25, 4.0))));
    }

    public void SelectSubtitleTrack(long trackId)
    {
        if (trackId < 0)
        {
            MpvExternalSubtitle? deferred = null;
            string? userAgent = null;
            long generation;
            lock (_gate)
            {
                if (IsDisposing) return;
                generation = _loadGeneration;
                userAgent = _currentSource?.UserAgent;
                for (var i = 0; i < _deferredSubtitles.Count; i++)
                {
                    if (_deferredSubtitles[i].VirtualId != trackId)
                        continue;

                    deferred = _deferredSubtitles[i].Subtitle;
                    _deferredSubtitles.RemoveAt(i);
                    break;
                }
            }

            if (deferred is null || string.IsNullOrWhiteSpace(deferred.Url))
                return;

            QueueExternalSubtitleLoad(generation, deferred, userAgent);
            return;
        }

        Enqueue(() => Check(Native.SetPropertyString(_handle, "sid",
            trackId == 0 ? "no" : trackId.ToString(CultureInfo.InvariantCulture))));
    }

    public void SetSubtitlePosition(double percent)
    {
        var clamped = Math.Clamp(percent, 0.0, 150.0);
        lock (_subPosGate)
        {
            _pendingSubtitlePosition = clamped;
            if (_subPosQueued) return;
            _subPosQueued = true;
            Enqueue(DispatchPendingSubtitlePosition);
        }
    }

    public void SelectAudioTrack(long trackId)
    {
        if (trackId == 0)
            return;

        if (trackId < 0)
        {
            MpvExternalAudioTrack? deferred = null;
            long generation;
            lock (_gate)
            {
                if (IsDisposing) return;
                generation = _loadGeneration;
                for (var i = 0; i < _externalAudioSlots.Count; i++)
                {
                    var slot = _externalAudioSlots[i];
                    if (slot.NativeId.HasValue || slot.VirtualId != trackId)
                        continue;

                    if (slot.IsLoading)
                        return;

                    _externalAudioSlots[i] = slot with { IsLoading = true };
                    deferred = slot.Track;
                    break;
                }
            }

            if (deferred is null || string.IsNullOrWhiteSpace(deferred.Url))
                return;

            var audio = deferred;
            Enqueue(() =>
            {
                if (IsDisposing || _handle == 0 || generation != Volatile.Read(ref _loadGeneration))
                    return;
                TryAddExternalAudio(audio, trackId, generation);
            });
            return;
        }

        Enqueue(() => Check(Native.SetPropertyString(_handle, "aid",
            trackId.ToString(CultureInfo.InvariantCulture))));
    }

    public void SetKeepOpen(bool keepOpen)
    {
        if (_handle == 0 || IsDisposing) return;
        Enqueue(() =>
        {
            if (!IsDisposing && _handle != 0)
                Check(Native.SetPropertyString(_handle, "keep-open", keepOpen ? "always" : "no"));
        });
    }

    public void SeekRelative(double seconds)
    {
        Enqueue(() => Check(Native.Command(_handle, "seek",
            seconds.ToString(CultureInfo.InvariantCulture), "relative+exact")));
    }

    public void SeekAbsolute(double seconds, bool exact = true)
    {
        lock (_seekGate)
        {
            _pendingSeek = (seconds, exact);
            if (_seekQueued) return;
            _seekQueued = true;
            Enqueue(DispatchPendingSeek);
        }
    }

    public void SeekToLiveEdge()
    {
        Enqueue(() =>
        {
            if (IsDisposing || _handle == 0)
                return;

            double? target = null;
            lock (_gate)
            {
                // Leave a ~10s safety margin behind the absolute playlist end so jumping to live
                // doesn't immediately starve the buffer and stall waiting for the next HLS segment.
                if (_state.Duration > TimeSpan.FromSeconds(15))
                    target = Math.Max(0, _state.Duration.TotalSeconds - 10.0);
                else if (_state.Duration > TimeSpan.Zero)
                    target = Math.Max(0, _state.Duration.TotalSeconds - 2.0);
            }

            if (target is { } secs)
                Native.Command(_handle, "seek", secs.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute");
            else
                Native.Command(_handle, "seek", "100", "absolute-percent");
        });
    }

    public PlaybackStats? GetPlaybackStats(bool includeTracks = false, string? fallbackTitle = null)
    {
        EnsureInitialized();
        if (!IsAvailable || IsDisposing || _handle == 0)
            return null;

        MpvState snapshot;
        lock (_gate)
        {
            if (_handle == 0 || !_state.HasMedia)
                return null;
            snapshot = _state;
        }

        return MpvTrackParser.ReadStats(Native, _handle, snapshot, includeTracks, fallbackTitle,
            ref _mpvVersion, ref _ffmpegVersion);
    }

    public static void Warmup()
    {
        _ = LibMpvNative.IsAvailable();
    }

    private void CompleteNativeTeardown()
    {
        Task? initTask;
        lock (_initLock)
        {
            initTask = _initTask;
        }

        if (initTask is not null)
            try
            {
                initTask.GetAwaiter().GetResult();
            }
            catch
            {
            }

        var handle = _handle;
        if (Volatile.Read(ref _initialized) && _isAvailable && handle != 0)
            try
            {
                Native.Command(handle, "stop");
            }
            catch
            {
            }

        _commands.Writer.TryComplete();
        try
        {
            _commandPump?.GetAwaiter().GetResult();
        }
        catch
        {
        }

        if (handle != 0) Native.Wakeup(handle);
        try
        {
            _eventPump?.GetAwaiter().GetResult();
        }
        catch
        {
        }

        if (handle != 0) Native.Destroy(handle);
        _handle = 0;
        if (_lazyNative.IsValueCreated) _lazyNative.Value.Dispose();
        lock (_gate)
        {
            CleanupPreparedSubtitlesLocked();
        }
    }

    private long ResetPlaybackStateLocked(MpvMediaSource? nextSource)
    {
        var generation = InvalidateLoadLocked();
        CleanupPreparedSubtitlesLocked();
        _currentSource = nextSource;
        _deferredSubtitles.Clear();
        _externalAudioSlots.Clear();
        _pendingRendererResume = null;
        _lastErrorMessage = null;
        _lastHttpErrorStatus = null;
        _lastEmittedPosition = TimeSpan.Zero;
        _lastEmittedBufferedUntil = TimeSpan.Zero;
        _lastTimePosEmitTimestamp = 0;
        _lastCacheTimeEmitTimestamp = 0;
        _state = _state with
        {
            Position = TimeSpan.Zero,
            Duration = TimeSpan.Zero,
            IsPaused = nextSource is null,
            IsSeekable = nextSource is not null && _state.IsSeekable,
            HasMedia = false,
            IsLoading = nextSource is not null,
            IsBuffering = false,
            BufferingPercent = 0,
            IsLive = nextSource?.IsLive ?? false,
            IsDvrEnabled = nextSource?.IsDvrEnabled ?? false,
            SubtitleTracks = [],
            AudioTracks = [],
            Chapters = [],
            IsEofReached = false,
            BufferedUntil = TimeSpan.Zero,
            IsNetworkStream = nextSource is not null && IsNetworkMediaSource(nextSource)
        };
        return generation;
    }

    internal static long? ComputeTargetDelayMicroseconds(long targetTime, long nowUs, long? nowNs)
    {
        const long maxReasonableDelayUs = 250_000;
        const long unitMatchWindowUs = 500_000;

        if (targetTime <= 0)
            return null;

        long delayUs;
        if (nowNs.HasValue)
        {
            // libmpv 2.x returns target_time in nanoseconds (mpv_get_time_ns), whereas
            // older libmpv 1.x returns microseconds (mpv_get_time_us). Compare against both
            // clocks so either ABI produces the true delta without stalling.
            var deltaFromNsUs = (targetTime - nowNs.Value) / 1000;
            var deltaFromUs = targetTime - nowUs;

            if (Math.Abs(deltaFromNsUs) <= unitMatchWindowUs &&
                Math.Abs(deltaFromNsUs) <= Math.Abs(deltaFromUs))
                delayUs = deltaFromNsUs;
            else if (Math.Abs(deltaFromUs) <= unitMatchWindowUs)
                delayUs = deltaFromUs;
            else
                return null;
        }
        else
        {
            delayUs = targetTime - nowUs;
            if (Math.Abs(delayUs) > unitMatchWindowUs)
                return null;
        }

        return delayUs <= 0 ? null : Math.Min(delayUs, maxReasonableDelayUs);
    }

    private void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized) || IsDisposing) return;
        lock (_initLock)
        {
            if (_initialized || IsDisposing) return;
            var native = _lazyNative.Value;
            _isAvailable = native.IsAvailable;
            _availabilityError = native.AvailabilityError;
            if (!_isAvailable)
            {
                Logger.Warning("libmpv native library is not available: {Error}", _availabilityError);
                Volatile.Write(ref _initialized, true);
                return;
            }

            try
            {
                _handle = native.Create();
                if (_handle == 0) throw new MpvEngineException("mpv_create returned no handle.");
                foreach (var (option, value) in RequiredOptions)
                    Check(native.SetOptionString(_handle, option, value));
                foreach (var (option, value) in OptionalOptions)
                    TrySetOptionalOption(native, option, value);
                Check(native.Initialize(_handle));
                Check(native.RequestLogMessages(_handle, "info"));
                foreach (var (property, format) in ObservedProperties)
                    Observe(property, format);
                _commandPump = Task.Run(PumpCommandsAsync);
                _eventPump = Task.Run(PumpEvents);
                Logger.Debug("MpvEngine initialized successfully");
            }
            catch (Exception exception)
            {
                Logger.Error(exception, "Failed to initialize MpvEngine handle or options");
                _availabilityError = DiagnosticSanitizer.Sanitize(exception.Message);
                _isAvailable = false;
                if (_handle != 0) native.Destroy(_handle);
                _handle = 0;
            }
            finally
            {
                Volatile.Write(ref _initialized, true);
            }
        }
    }

    private void ApplySource(long generation, MpvMediaSource source)
    {
        if (IsDisposing || _handle == 0 || generation != Volatile.Read(ref _loadGeneration))
            return;

        try
        {
            Check(Native.SetPropertyString(_handle, "user-agent",
                string.IsNullOrWhiteSpace(source.UserAgent) ? "libmpv" : source.UserAgent));
            Check(Native.Command(_handle, "change-list", "audio-files", "clr", string.Empty));
            if (!string.IsNullOrWhiteSpace(source.AudioUri))
                Check(Native.Command(_handle, "change-list", "audio-files", "append", source.AudioUri));
            Check(Native.SetPropertyString(_handle, "sid", source.AutoSelectEmbeddedSubtitles ? "auto" : "no"));
            // VOD progressive/adaptive streams benefit from 10MB HTTP Range requests, whereas
            // live HLS segments are small (2-5s) and playlists shouldn't use large Range requests.
            var isHls = source.IsLive || source.VideoUri.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            Check(Native.SetPropertyString(_handle, "stream-lavf-o",
                isHls ? string.Empty : "request_size=10485760"));
            Check(Native.SetPropertyString(_handle, "demuxer-readahead-secs",
                source.IsLive ? "30" : "20"));
            Check(Native.SetPropertyString(_handle, "cache-pause-wait",
                source.IsLive ? "2" : "1"));
            Check(Native.SetPropertyString(_handle, "hls-bitrate",
                source.IsLive && source.LiveTargetBitrate is { } bps and > 0
                    ? bps.ToString(CultureInfo.InvariantCulture)
                    : "max"));
            Check(Native.SetPropertyFlag(_handle, "pause", false));
            Check(Native.SetPropertyString(_handle, "keep-open", source.KeepOpen ? "always" : "no"));

            lock (_gate)
            {
                if (IsDisposing || generation != _loadGeneration) return;

                Check(Native.Command(_handle, "loadfile", source.VideoUri, "replace"));
                if (long.TryParse(Native.GetPropertyString(_handle, "playlist/0/id"),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var entryId))
                {
                    _submittedEntryId = entryId;
                    _submittedGeneration = generation;
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            FailLoadGeneration(generation, exception.Message);
            return;
        }

        FailLoadGeneration(generation, "Could not identify the embedded player playlist entry.");
    }

    private void DispatchPendingSeek()
    {
        (double Seconds, bool Exact) target;
        lock (_seekGate)
        {
            if (!_pendingSeek.HasValue)
            {
                _seekQueued = false;
                return;
            }

            target = _pendingSeek.Value;
            _pendingSeek = null;
            _seekQueued = false;
        }

        Check(Native.Command(_handle, "seek",
            target.Seconds.ToString(CultureInfo.InvariantCulture),
            target.Exact ? "absolute+exact" : "absolute+keyframes"));
    }

    private void DispatchPendingSubtitlePosition()
    {
        double target;
        lock (_subPosGate)
        {
            if (!_pendingSubtitlePosition.HasValue)
            {
                _subPosQueued = false;
                return;
            }

            target = _pendingSubtitlePosition.Value;
            _pendingSubtitlePosition = null;
            _subPosQueued = false;
        }

        if (IsDisposing || _handle == 0)
            return;

        if (Math.Abs(target - _lastAppliedSubtitlePosition) < 0.05)
            return;

        _lastAppliedSubtitlePosition = target;
        Check(Native.SetPropertyDouble(_handle, "sub-pos", target));
    }

    private async Task PumpCommandsAsync()
    {
        await foreach (var command in _commands.Reader.ReadAllAsync())
        {
            if (IsDisposing) continue;
            try
            {
                command();
            }
            catch (Exception exception)
            {
                PublishEngineError(exception.Message);
            }
        }
    }

    private void PumpEvents()
    {
        while (!IsDisposing && _handle != 0)
        {
            var mpvEvent = Native.WaitEvent(_handle, -1);
            switch (mpvEvent.EventId)
            {
                case (int)LibMpvEventId.None:
                    continue;
                case (int)LibMpvEventId.Shutdown:
                    return;
                default:
                    try
                    {
                        HandleEvent(mpvEvent);
                    }
                    catch (Exception exception)
                    {
                        PublishEngineError(exception.Message);
                    }

                    break;
            }
        }
    }

    internal unsafe void HandleEvent(LibMpvEvent mpvEvent)
    {
        long generation;
        switch ((LibMpvEventId)mpvEvent.EventId)
        {
            case LibMpvEventId.LogMessage:
                HandleLogMessage(mpvEvent.Data);
                break;
            case LibMpvEventId.PropertyChange:
                HandlePropertyChange(mpvEvent.Data);
                break;
            case LibMpvEventId.StartFile:
                lock (_gate)
                {
                    _playingEntryId = mpvEvent.Data == 0
                        ? null
                        : ((LibMpvEventStartFile*)mpvEvent.Data)->PlaylistEntryId;
                    _lastHttpErrorStatus = null;
                }

                break;
            case LibMpvEventId.FileLoaded:
                lock (_gate)
                {
                    if (!IsCurrentNativeFileLocked()) break;
                    generation = _loadGeneration;
                }

                HandleFileLoaded(generation);
                break;
            case LibMpvEventId.PlaybackRestart:
                lock (_gate)
                {
                    if (!IsCurrentNativeFileLocked() || !_state.HasMedia || !_state.IsLoading) break;
                    _state = _state with { IsLoading = false };
                    generation = _loadGeneration;
                }

                PublishState(generation);
                break;
            case LibMpvEventId.VideoReconfig:
                LogHardwareDecodingStatus();
                break;
            case LibMpvEventId.EndFile:
                if (mpvEvent.Data != 0)
                    HandleEndFile(*(LibMpvEventEndFile*)mpvEvent.Data);
                break;
        }
    }

    internal void HandleFileLoaded(long? expectedGeneration = null)
    {
        _lastReportedHwdec = null;
        var nativeSubtitleTracks = MpvTrackParser.ReadSubtitleTracks(Native, _handle);
        var nativeAudioTracks = MpvTrackParser.ReadAudioTracks(Native, _handle);
        var chapters = MpvTrackParser.ReadChapters(Native, _handle);

        MpvMediaSource? source;
        List<MpvExternalSubtitle>? eagerSubtitles = null;
        long generation;
        lock (_gate)
        {
            if (expectedGeneration.HasValue && expectedGeneration != _loadGeneration)
                return;

            source = _currentSource;
            generation = Volatile.Read(ref _loadGeneration);
            _deferredSubtitles.Clear();
            _externalAudioSlots.Clear();

            if (source?.ExternalSubtitles is { Count: > 0 } externalSubs)
            {
                long nextVirtualId = -1;
                foreach (var sub in externalSubs)
                {
                    if (string.IsNullOrWhiteSpace(sub.Url)) continue;
                    if (sub.IsSelected)
                    {
                        eagerSubtitles ??= [];
                        eagerSubtitles.Add(sub);
                    }
                    else
                    {
                        _deferredSubtitles.Add((nextVirtualId--, sub));
                    }
                }
            }

            if (source?.ExternalAudioTracks is { Count: > 0 } externalAudio)
            {
                var initialNativeId = nativeAudioTracks.FirstOrDefault(static t => t.IsSelected)?.Id ??
                                      nativeAudioTracks.FirstOrDefault()?.Id;
                long nextAudioVirtualId = -1;
                var matchedInitial = false;

                for (var i = 0; i < externalAudio.Count; i++)
                {
                    var track = externalAudio[i];
                    if (string.IsNullOrWhiteSpace(track.Url)) continue;

                    var isInitial = !matchedInitial &&
                                    (track.IsSelected ||
                                     string.Equals(track.Url, source.AudioUri, StringComparison.Ordinal));
                    if (isInitial)
                    {
                        matchedInitial = true;
                        _externalAudioSlots.Add(new ExternalAudioSlot(
                            nextAudioVirtualId--,
                            initialNativeId,
                            i,
                            track,
                            false));
                    }
                    else
                    {
                        _externalAudioSlots.Add(new ExternalAudioSlot(
                            nextAudioVirtualId--,
                            null,
                            i,
                            track,
                            false));
                    }
                }
            }

            var mergedSubtitles = MergeSubtitleTracksLocked(nativeSubtitleTracks);
            var mergedAudioTracks = MergeAudioTracksLocked(nativeAudioTracks);
            _state = _state with
            {
                HasMedia = true,
                IsLive = source?.IsLive ?? _state.IsLive,
                IsDvrEnabled = source?.IsDvrEnabled ?? _state.IsDvrEnabled,
                SubtitleTracks = mergedSubtitles,
                AudioTracks = mergedAudioTracks,
                Chapters = chapters
            };
        }

        if (eagerSubtitles is { Count: > 0 } && source is not null)
            foreach (var sub in eagerSubtitles)
                QueueExternalSubtitleLoad(generation, sub, source.UserAgent);

        var hasPostLoadWork = source is not null &&
                              (source.StartPosition > TimeSpan.Zero ||
                               source.StartPaused ||
                               source.RestoreVolume.HasValue ||
                               source.RestoreSpeed.HasValue);

        if (hasPostLoadWork && source is not null)
            Enqueue(() =>
            {
                if (IsDisposing || _handle == 0 || generation != Volatile.Read(ref _loadGeneration))
                    return;

                if (source.RestoreVolume is { } vol)
                    Check(Native.SetPropertyDouble(_handle, "volume", Math.Clamp(vol, 0, 100)));
                if (source.RestoreSpeed is { } spd)
                    Check(Native.SetPropertyDouble(_handle, "speed", Math.Clamp(spd, 0.25, 4.0)));
                if (source.StartPosition is { } pos && pos > TimeSpan.Zero)
                    Check(Native.Command(_handle, "seek",
                        pos.TotalSeconds.ToString(CultureInfo.InvariantCulture), "absolute+exact"));
                if (source.StartPaused)
                    Check(Native.SetPropertyFlag(_handle, "pause", true));
            });

        PublishState(generation);
        LogHardwareDecodingStatus();
    }

    private void HandleEndFile(LibMpvEventEndFile endFile)
    {
        MpvMediaEndedEventArgs? endedArgs = null;
        long generation;
        lock (_gate)
        {
            if (IsDisposing || !IsCurrentNativeFileLocked() || _playingEntryId != endFile.PlaylistEntryId)
                return;

            _playingEntryId = null;
            generation = _loadGeneration;

            switch (endFile.Reason)
            {
                case LibMpvEndFileReason.Redirect when endFile.PlaylistInsertEntries > 0:
                    _submittedEntryId = endFile.PlaylistInsertId;
                    return;
                case LibMpvEndFileReason.Eof:
                    endedArgs = new MpvMediaEndedEventArgs(MpvEndReason.Eof, null, null);
                    break;
                case LibMpvEndFileReason.Error:
                {
                    var detail = string.IsNullOrWhiteSpace(_lastErrorMessage)
                        ? Native.ErrorString(endFile.Error)
                        : _lastErrorMessage;
                    var httpStatus = _lastHttpErrorStatus ?? ParseHttpStreamErrorStatus(detail);
                    _state = _state with
                    {
                        HasMedia = false,
                        IsLoading = false,
                        IsEofReached = false,
                        BufferedUntil = TimeSpan.Zero,
                        IsNetworkStream = false
                    };
                    endedArgs = new MpvMediaEndedEventArgs(MpvEndReason.Error,
                        DiagnosticSanitizer.Sanitize(detail), httpStatus);
                    break;
                }
                case LibMpvEndFileReason.Stop:
                case LibMpvEndFileReason.Quit:
                    endedArgs = new MpvMediaEndedEventArgs(MpvEndReason.Stop, null, null);
                    break;
            }
        }

        if (endedArgs is null) return;

        if (endedArgs.Reason == MpvEndReason.Error)
        {
            PublishState(generation);
            RequestRender();
        }

        Dispatch(() =>
        {
            if (generation == Volatile.Read(ref _loadGeneration))
                MediaEnded?.Invoke(this, endedArgs);
        });
    }

    private unsafe void HandlePropertyChange(nint data)
    {
        if (data == 0) return;
        var property = *(LibMpvEventProperty*)data;
        var name = Marshal.PtrToStringUTF8(property.Name);
        switch (name)
        {
            case null:
                return;
            case "hwdec-current":
                LogHardwareDecodingStatus();
                return;
            case "track-list/count":
                RefreshTracks();
                return;
        }

        if (property.Format == LibMpvFormat.None || property.Data == 0)
        {
            switch (name)
            {
                case "sid":
                    lock (_gate)
                    {
                        _state = _state with
                        {
                            SubtitleTracks = MpvTrackParser.WithSelectedSubtitle(_state.SubtitleTracks, 0)
                        };
                    }

                    PublishState();
                    break;
                case "demuxer-cache-time":
                {
                    bool changed;
                    lock (_gate)
                    {
                        changed = _state.BufferedUntil != TimeSpan.Zero;
                        _lastEmittedBufferedUntil = TimeSpan.Zero;
                        _lastCacheTimeEmitTimestamp = 0;
                        if (changed)
                            _state = _state with { BufferedUntil = TimeSpan.Zero };
                    }

                    if (changed)
                        PublishState();
                    break;
                }
            }

            return;
        }

        var shouldEmit = true;
        lock (_gate)
        {
            switch (name)
            {
                case "time-pos" when property.Format == LibMpvFormat.Double:
                {
                    var newPosition = ToTimeSpan(*(double*)property.Data);
                    _state = _state with { Position = newPosition };
                    var nowTimestamp = Stopwatch.GetTimestamp();
                    shouldEmit = _lastTimePosEmitTimestamp == 0 ||
                                 Math.Abs((newPosition - _lastEmittedPosition).TotalSeconds) >=
                                 TimePosEmitDeltaSeconds ||
                                 Stopwatch.GetElapsedTime(_lastTimePosEmitTimestamp, nowTimestamp).TotalMilliseconds >=
                                 TimePosEmitIntervalMs;
                    if (shouldEmit)
                    {
                        _lastEmittedPosition = newPosition;
                        _lastTimePosEmitTimestamp = nowTimestamp;
                    }

                    break;
                }
                case "duration" when property.Format == LibMpvFormat.Double:
                    _state = _state with { Duration = ToTimeSpan(*(double*)property.Data) };
                    break;
                case "pause" when property.Format == LibMpvFormat.Flag:
                    _state = _state with { IsPaused = *(int*)property.Data != 0 };
                    break;
                case "eof-reached" when property.Format == LibMpvFormat.Flag:
                    _state = _state with { IsEofReached = *(int*)property.Data != 0 };
                    break;
                case "mute" when property.Format == LibMpvFormat.Flag:
                    _state = _state with { IsMuted = *(int*)property.Data != 0 };
                    break;
                case "volume" when property.Format == LibMpvFormat.Double:
                    _state = _state with { Volume = *(double*)property.Data };
                    break;
                case "speed" when property.Format == LibMpvFormat.Double:
                    _state = _state with { Speed = *(double*)property.Data };
                    break;
                case "seekable" when property.Format == LibMpvFormat.Flag:
                    _state = _state with { IsSeekable = *(int*)property.Data != 0 };
                    break;
                case "sid" when property.Format == LibMpvFormat.Int64:
                    _state = _state with
                    {
                        SubtitleTracks =
                        MpvTrackParser.WithSelectedSubtitle(_state.SubtitleTracks, *(long*)property.Data)
                    };
                    break;
                case "aid" when property.Format == LibMpvFormat.Int64:
                    _state = _state with
                    {
                        AudioTracks =
                        MpvTrackParser.WithSelectedAudio(_state.AudioTracks, *(long*)property.Data)
                    };
                    break;
                case "paused-for-cache" when property.Format == LibMpvFormat.Flag:
                    _state = _state with { IsBuffering = *(int*)property.Data != 0 };
                    break;
                case "cache-buffering-state" when property.Format == LibMpvFormat.Int64:
                    _state = _state with
                    {
                        BufferingPercent = (int)Math.Clamp(*(long*)property.Data, 0, 100)
                    };
                    break;
                case "demuxer-cache-time" when property.Format == LibMpvFormat.Double:
                {
                    var newBufferedUntil = ToTimeSpan(*(double*)property.Data);
                    _state = _state with { BufferedUntil = newBufferedUntil };
                    var nowTimestamp = Stopwatch.GetTimestamp();
                    shouldEmit = _lastCacheTimeEmitTimestamp == 0 ||
                                 Math.Abs((newBufferedUntil - _lastEmittedBufferedUntil).TotalSeconds) >=
                                 CacheTimeEmitDeltaSeconds ||
                                 Stopwatch.GetElapsedTime(_lastCacheTimeEmitTimestamp, nowTimestamp)
                                     .TotalMilliseconds >=
                                 CacheTimeEmitIntervalMs;
                    if (shouldEmit)
                    {
                        _lastEmittedBufferedUntil = newBufferedUntil;
                        _lastCacheTimeEmitTimestamp = nowTimestamp;
                    }

                    break;
                }
                default:
                    return;
            }
        }

        if (shouldEmit)
            PublishState();
    }

    private void RefreshTracks()
    {
        long generation;
        lock (_gate)
        {
            if (!_state.HasMedia) return;
            generation = _loadGeneration;
        }

        var subtitleTracks = MpvTrackParser.ReadSubtitleTracks(Native, _handle);
        var audioTracks = MpvTrackParser.ReadAudioTracks(Native, _handle);
        lock (_gate)
        {
            if (!_state.HasMedia || generation != _loadGeneration) return;
            _state = _state with
            {
                SubtitleTracks = MergeSubtitleTracksLocked(subtitleTracks),
                AudioTracks = MergeAudioTracksLocked(audioTracks)
            };
        }

        PublishState();
    }

    private List<MpvAudioTrack> MergeAudioTracksLocked(List<MpvAudioTrack> nativeTracks)
    {
        if (_externalAudioSlots.Count == 0)
            return nativeTracks;

        var nativeById = new Dictionary<long, MpvAudioTrack>(nativeTracks.Count);
        foreach (var native in nativeTracks)
            nativeById[native.Id] = native;

        var claimedNativeIds = new HashSet<long>();
        foreach (var slot in _externalAudioSlots)
        {
            if (slot.NativeId is { } nativeId && nativeById.ContainsKey(nativeId))
                claimedNativeIds.Add(nativeId);
        }

        for (var i = 0; i < _externalAudioSlots.Count; i++)
        {
            var slot = _externalAudioSlots[i];
            if (slot.NativeId is { } existingId && nativeById.ContainsKey(existingId))
                continue;
            if (!slot.IsLoading && slot.NativeId is null)
                continue;

            MpvAudioTrack? matched = null;
            foreach (var candidate in nativeTracks)
            {
                if (claimedNativeIds.Contains(candidate.Id))
                    continue;

                if (string.Equals(candidate.Label, slot.Track.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(slot.Track.LanguageCode) &&
                     string.Equals(candidate.Language, slot.Track.LanguageCode, StringComparison.OrdinalIgnoreCase)))
                {
                    matched = candidate;
                    break;
                }
            }

            matched ??= nativeTracks.FirstOrDefault(t => !claimedNativeIds.Contains(t.Id));
            if (matched is not null)
            {
                claimedNativeIds.Add(matched.Id);
                _externalAudioSlots[i] = slot with { NativeId = matched.Id, IsLoading = false };
            }
        }

        var merged = new List<MpvAudioTrack>(_externalAudioSlots.Count);
        foreach (var slot in _externalAudioSlots.OrderBy(static s => s.Order))
        {
            if (slot.NativeId is { } nativeId && nativeById.TryGetValue(nativeId, out var native))
            {
                merged.Add(new MpvAudioTrack(
                    native.Id,
                    slot.Track.TrackId,
                    slot.Track.LanguageCode,
                    slot.Track.DisplayName,
                    native.IsSelected,
                    slot.Track.IsDefault,
                    slot.Track.IsAutoDubbed));
            }
            else
            {
                merged.Add(new MpvAudioTrack(
                    slot.VirtualId,
                    slot.Track.TrackId,
                    slot.Track.LanguageCode,
                    slot.Track.DisplayName,
                    slot.IsLoading,
                    slot.Track.IsDefault,
                    slot.Track.IsAutoDubbed));
            }
        }

        return merged;
    }

    private void TryAddExternalAudio(MpvExternalAudioTrack track, long virtualId, long generation)
    {
        var title = string.IsNullOrWhiteSpace(track.DisplayName) ? track.LanguageCode : track.DisplayName;
        try
        {
            Check(Native.Command(_handle, "async", "audio-add", track.Url, "select", title, track.LanguageCode));
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load audio track {Language} ({Label})", track.LanguageCode, title);
            lock (_gate)
            {
                if (generation == _loadGeneration)
                {
                    for (var i = 0; i < _externalAudioSlots.Count; i++)
                    {
                        if (_externalAudioSlots[i].VirtualId == virtualId)
                        {
                            _externalAudioSlots[i] = _externalAudioSlots[i] with { IsLoading = false };
                            break;
                        }
                    }
                }
            }
        }
    }

    private List<MpvSubtitleTrack> MergeSubtitleTracksLocked(List<MpvSubtitleTrack> nativeTracks)
    {
        if (_deferredSubtitles.Count == 0)
            return nativeTracks;

        List<MpvSubtitleTrack> merged = [.. nativeTracks];
        foreach (var (virtualId, sub) in _deferredSubtitles)
        {
            var label = MpvTrackParser.FormatSubtitleLabel(sub.DisplayName, sub.LanguageCode, virtualId);
            merged.Add(new MpvSubtitleTrack(
                virtualId,
                string.IsNullOrWhiteSpace(sub.LanguageCode) ? label : sub.LanguageCode,
                label,
                false));
        }

        return merged;
    }

    private void QueueExternalSubtitleLoad(long generation, MpvExternalSubtitle sub, string? userAgent)
    {
        if (_subtitlePreparer is null)
        {
            Enqueue(() =>
            {
                if (IsDisposing || _handle == 0 || generation != Volatile.Read(ref _loadGeneration))
                    return;
                TryAddExternalSubtitle(sub, sub.Url);
            });
            return;
        }

        CancellationToken ct;
        lock (_gate)
        {
            if (IsDisposing || generation != _loadGeneration)
                return;

            _subtitlePrepCts ??= new CancellationTokenSource();
            ct = _subtitlePrepCts.Token;
        }

        _ = PrepareAndAddExternalSubtitleAsync(generation, sub, userAgent, ct);
    }

    private async Task PrepareAndAddExternalSubtitleAsync(
        long generation,
        MpvExternalSubtitle sub,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        PreparedExternalSubtitle prepared;
        try
        {
            prepared = await _subtitlePreparer!
                .PrepareAsync(sub, userAgent, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex,
                "Unexpected error preparing subtitle track {Language}; falling back to original URL",
                sub.LanguageCode);
            prepared = new PreparedExternalSubtitle(sub.Url);
        }

        lock (_gate)
        {
            if (IsDisposing || generation != _loadGeneration)
            {
                TryDeleteTempSubtitleFile(prepared.TempFilePath);
                return;
            }

            if (!string.IsNullOrWhiteSpace(prepared.TempFilePath))
                _ownedTempSubtitleFiles.Add(prepared.TempFilePath);
        }

        Enqueue(() =>
        {
            if (IsDisposing || _handle == 0 || generation != Volatile.Read(ref _loadGeneration))
                return;
            TryAddExternalSubtitle(sub, prepared.SourceUri);
        });
    }

    private void CleanupPreparedSubtitlesLocked()
    {
        if (_subtitlePrepCts is not null)
        {
            try
            {
                _subtitlePrepCts.Cancel();
            }
            catch
            {
            }

            _subtitlePrepCts.Dispose();
            _subtitlePrepCts = null;
        }

        if (_ownedTempSubtitleFiles.Count == 0)
            return;

        foreach (var path in _ownedTempSubtitleFiles)
            TryDeleteTempSubtitleFile(path);

        _ownedTempSubtitleFiles.Clear();
    }

    private static void TryDeleteTempSubtitleFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private void TryAddExternalSubtitle(MpvExternalSubtitle sub, string sourceUri)
    {
        var title = string.IsNullOrWhiteSpace(sub.DisplayName) ? sub.LanguageCode : sub.DisplayName;
        try
        {
            Check(Native.Command(_handle, "async", "sub-add", sourceUri, "select", title, sub.LanguageCode));
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load subtitle track {Language} ({Label})", sub.LanguageCode, title);
        }
    }

    private unsafe void HandleLogMessage(nint data)
    {
        if (data == 0) return;
        var message = *(LibMpvEventLogMessage*)data;
        var prefix = Marshal.PtrToStringUTF8(message.Prefix) ?? "unknown";
        var text = DiagnosticSanitizer.Sanitize(Marshal.PtrToStringUTF8(message.Text)?.TrimEnd('\r', '\n'));
        if (string.IsNullOrWhiteSpace(text)) return;

        if (TryParseStreamDelay(text, out var streamDelay))
            Dispatch(() => StreamDelayDetected?.Invoke(this, streamDelay));

        if (message.LogLevel <= LibMpvLogLevel.Error ||
            (message.LogLevel <= LibMpvLogLevel.Warn && text.Contains("ERROR", StringComparison.OrdinalIgnoreCase)))
            lock (_gate)
            {
                if (IsCurrentNativeFileLocked())
                {
                    _lastErrorMessage = text;
                    // Preserve the first HTTP status code (e.g. 403) before a later generic error overwrites text.
                    if (_lastHttpErrorStatus is null && ParseHttpStreamErrorStatus(text) is { } status)
                        _lastHttpErrorStatus = status;
                }
            }

        switch (message.LogLevel)
        {
            case LibMpvLogLevel.Fatal:
            case LibMpvLogLevel.Error:
                Logger.Error("[mpv:{Prefix}] {Message}", prefix, text);
                break;
            case LibMpvLogLevel.Warn:
                Logger.Warning("[mpv:{Prefix}] {Message}", prefix, text);
                break;
            case LibMpvLogLevel.Info:
                Logger.Information("[mpv:{Prefix}] {Message}", prefix, text);
                break;
            default:
                Logger.Debug("[mpv:{Prefix}] {Message}", prefix, text);
                break;
        }
    }

    private void LogHardwareDecodingStatus()
    {
        if (_handle == 0) return;
        var hwdec = Native.GetPropertyString(_handle, "hwdec-current") ?? "no";
        if (string.Equals(hwdec, _lastReportedHwdec, StringComparison.Ordinal)) return;
        _lastReportedHwdec = hwdec;
        Logger.Information("Hardware decoding active: {Hwdec}", hwdec);
    }

    private bool IsCurrentNativeFileLocked()
    {
        return _playingEntryId.HasValue &&
               _playingEntryId == _submittedEntryId &&
               _submittedGeneration == _loadGeneration;
    }

    private long InvalidateLoadLocked()
    {
        var generation = _loadGeneration + 1;
        Volatile.Write(ref _loadGeneration, generation);
        return generation;
    }

    private void FailLoadGeneration(long generation, string detail)
    {
        var shouldPublish = false;
        lock (_gate)
        {
            if (!IsDisposing && generation == Volatile.Read(ref _loadGeneration))
            {
                _state = _state with { IsLoading = false, HasMedia = false, IsEofReached = false };
                shouldPublish = true;
            }
        }

        if (!shouldPublish) return;
        PublishState(generation);
        RequestRender();
        PublishEngineError(detail, generation);
    }

    private void TrySetOptionalOption(ILibMpvNativeApi native, string name, string value)
    {
        var result = native.SetOptionString(_handle, name, value);
        if (result < 0)
            Logger.Debug("Optional mpv option {Option}={Value} was not applied: {Error}",
                name, value, native.ErrorString(result));
    }

    private void Observe(string name, LibMpvFormat format)
    {
        Check(Native.ObserveProperty(_handle, 0, name, format));
    }

    private void Enqueue(Action action)
    {
        EnsureInitialized();
        if (!IsDisposing && !_commands.Writer.TryWrite(action))
            PublishEngineError("The embedded player is shutting down.");
    }

    private void PublishState(long? generation = null)
    {
        MpvState snapshot;
        lock (_gate)
        {
            if (generation.HasValue && generation != _loadGeneration) return;
            snapshot = _state;
        }

        Dispatch(() =>
        {
            if (!generation.HasValue || generation == Volatile.Read(ref _loadGeneration))
                StateChanged?.Invoke(this, snapshot);
        });
    }

    private void PublishEngineError(string detail, long? generation = null)
    {
        var sanitized = DiagnosticSanitizer.Sanitize(detail);
        Logger.Error("MpvEngine failure: {Detail}", sanitized);
        Dispatch(() =>
        {
            if (!generation.HasValue || generation == Volatile.Read(ref _loadGeneration))
                EngineError?.Invoke(this, sanitized);
        });
    }

    private void RequestRender()
    {
        Dispatch(() => RenderRequested?.Invoke(this, EventArgs.Empty));
    }

    private void Dispatch(Action action)
    {
        if (IsDisposing) return;
        _dispatch(() =>
        {
            if (!IsDisposing) action();
        });
    }

    private void Check(int result)
    {
        if (result < 0) throw new MpvEngineException(Native.ErrorString(result));
    }

    private static TimeSpan ToTimeSpan(double seconds)
    {
        return seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(seconds);
    }

    [GeneratedRegex(@"Waiting\s+(?<seconds>\d+(?:[.,]\d+)?)\s+seconds\s+for\s+the\s+stream\s+to\s+become\s+available",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StreamWaitRegex();

    [GeneratedRegex(@"\A\s*HTTP(?:\s+error)?\s+(?<status>\d{3})(?:\b|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpStreamErrorRegex();

    internal static bool TryParseStreamDelay(string text, out TimeSpan delay)
    {
        if (text.Contains("stream to become available", StringComparison.OrdinalIgnoreCase))
        {
            var match = StreamWaitRegex().Match(text);
            if (match.Success)
            {
                var secondsSpan = match.Groups["seconds"].ValueSpan;
                Span<char> normalized = stackalloc char[secondsSpan.Length];
                for (var i = 0; i < secondsSpan.Length; i++)
                    normalized[i] = secondsSpan[i] == ',' ? '.' : secondsSpan[i];

                if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                    seconds > 0)
                {
                    delay = TimeSpan.FromSeconds(seconds);
                    return true;
                }
            }
        }

        delay = TimeSpan.Zero;
        return false;
    }

    internal static int? ParseHttpStreamErrorStatus(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return null;

        var match = HttpStreamErrorRegex().Match(detail);
        return match.Success && int.TryParse(match.Groups["status"].ValueSpan, out var status)
            ? status
            : null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RenderUpdateCallback(nint context)
    {
        try
        {
            if (GCHandle.FromIntPtr(context).Target is MpvEngine { IsDisposing: false } engine)
                engine.RequestRender();
        }
        catch
        {
        }
    }

    private static bool IsNetworkMediaSource(MpvMediaSource source)
    {
        return Uri.TryCreate(source.VideoUri, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private sealed record ExternalAudioSlot(
        long VirtualId,
        long? NativeId,
        int Order,
        MpvExternalAudioTrack Track,
        bool IsLoading);

    private sealed class MpvEngineException(string message) : Exception(message);
}