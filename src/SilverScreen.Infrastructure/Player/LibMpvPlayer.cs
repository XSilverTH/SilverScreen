using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Player;

public sealed record LibMpvSubtitleTrack(long Id, string Language, string Label, bool IsSelected);

public sealed record LibMpvChapter(TimeSpan Start, string Title);

public sealed record LibMpvPlaybackState(
    int PlaylistIndex,
    TimeSpan Position,
    TimeSpan Duration,
    bool IsPaused,
    bool IsMuted,
    double Volume,
    double Speed,
    bool IsSeekable,
    bool HasMedia,
    bool IsLoading,
    IReadOnlyList<LibMpvSubtitleTrack> SubtitleTracks,
    IReadOnlyList<LibMpvChapter> Chapters,
    bool IsBuffering = false,
    int BufferingPercent = 0,
    bool IsLive = false);

public sealed partial class LibMpvPlayer : IDisposable
{
    private const double TimePosEmitDeltaSeconds = 0.20;
    private const double TimePosEmitIntervalMs = 150.0;
    private static readonly TimeSpan DefaultFreshStreamRetryDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxStreamAvailabilityDelay = TimeSpan.FromSeconds(30);
    private static readonly ILogger Logger = Log.ForContext<LibMpvPlayer>();

    private readonly Channel<Action> _commands = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private readonly Action<Action> _dispatch;
    private readonly Func<TimeSpan, CancellationToken, Task>? _streamAvailabilityWait;
    private readonly TimeSpan _freshStreamRetryDelay;
    private readonly Lock _gate = new();
    private readonly Lock _initLock = new();
    private readonly Lazy<ILibMpvNativeApi> _lazyNative;
    private readonly IYouTubeMediaResolver? _mediaResolver;
    private readonly Lock _seekGate = new();
    private string? _availabilityError;
    private Task? _commandPump;
    private ResolvedMedia? _currentResolvedMedia;
    private string? _currentVideoId;
    private Task? _eventPump;
    private string? _ffmpegVersion;
    private nint _handle;
    private bool _fastStartupForbidden;
    private bool _hasRetriedExpiredCurrentItem;
    private bool _initialized;
    private bool _isAvailable = true;
    private TimeSpan _lastEmittedPosition;
    private string? _lastErrorMessage;
    private long _lastRecoveryTimestamp;
    private string? _lastReportedHwdec;
    private long _lastTimePosEmitTimestamp;
    private CancellationTokenSource? _loadCts;
    private long _loadGeneration;
    private long _submittedGeneration;
    private long? _submittedEntryId;
    private long? _playingEntryId;
    private string? _mpvVersion;
    private (double Seconds, bool Exact)? _pendingSeek;
    private int _playlistIndex = -1;
    private AppPreferences? _preferences;
    private string _quality = "Best";
    private ReloadSnapshot? _reload;
    private nint _renderContext;
    private PlaybackRequest? _request;
    private bool _resumeAfterRenderer;
    private bool _seekQueued;

    private LibMpvPlaybackState _state = new(-1, TimeSpan.Zero, TimeSpan.Zero, true, false, 100, 1, false, false,
        false, [], []);

    private GCHandle _updateCallbackHandle;


    public LibMpvPlayer(Action<Action> dispatch, IYouTubeMediaResolver? mediaResolver = null)
        : this(new Lazy<ILibMpvNativeApi>(static () => new LibMpvNative()), dispatch, mediaResolver, null, true)
    {
    }

    internal LibMpvPlayer(
        ILibMpvNativeApi native,
        Action<Action> dispatch,
        IYouTubeMediaResolver? mediaResolver = null,
        TimeSpan? freshStreamRetryDelay = null,
        Func<TimeSpan, CancellationToken, Task>? streamAvailabilityWait = null)
        : this(new Lazy<ILibMpvNativeApi>(() => native), dispatch, mediaResolver, freshStreamRetryDelay,
            false, streamAvailabilityWait)
    {
    }

    private LibMpvPlayer(
        Lazy<ILibMpvNativeApi> lazyNative,
        Action<Action> dispatch,
        IYouTubeMediaResolver? mediaResolver = null,
        TimeSpan? freshStreamRetryDelay = null,
        bool lazy = false,
        Func<TimeSpan, CancellationToken, Task>? streamAvailabilityWait = null)
    {
        _lazyNative = lazyNative ?? throw new ArgumentNullException(nameof(lazyNative));
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _mediaResolver = mediaResolver;
        _freshStreamRetryDelay = freshStreamRetryDelay ?? DefaultFreshStreamRetryDelay;
        _streamAvailabilityWait = streamAvailabilityWait;
        if (!lazy) EnsureInitialized();
    }

    private ILibMpvNativeApi Native => _lazyNative.Value;

    public bool IsAvailable =>
        _initialized ? _isAvailable :
        _lazyNative.IsValueCreated ? _lazyNative.Value.IsAvailable :
        LibMpvNative.IsAvailable();

    public string? AvailabilityError =>
        _initialized ? _availabilityError :
        _lazyNative.IsValueCreated ? _lazyNative.Value.AvailabilityError :
        null;

    private bool IsDisposing { get; set; }

    public void Dispose()
    {
        if (IsDisposing) return;
        IsDisposing = true;

        CancellationTokenSource? loadCts;
        lock (_gate)
        {
            Volatile.Write(ref _loadGeneration, Volatile.Read(ref _loadGeneration) + 1);
            loadCts = _loadCts;
            _loadCts = null;
        }

        loadCts?.Cancel();
        loadCts?.Dispose();

        if (_initialized && _isAvailable && _handle != 0)
            try
            {
                Native.Command(_handle, "stop");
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

        if (_handle != 0) Native.Wakeup(_handle);
        try
        {
            _eventPump?.GetAwaiter().GetResult();
        }
        catch
        {
        }

        nint renderContext;
        lock (_gate)
        {
            renderContext = _renderContext;
            _renderContext = 0;
        }

        if (renderContext != 0)
        {
            Native.SetRenderUpdateCallback(renderContext, 0, 0);
            Native.FreeRenderContext(renderContext);
        }

        if (_updateCallbackHandle.IsAllocated) _updateCallbackHandle.Free();
        if (_handle != 0) Native.Destroy(_handle);
        _handle = 0;
        if (_lazyNative.IsValueCreated) _lazyNative.Value.Dispose();
    }

    private void EnsureInitialized()
    {
        if (_initialized || IsDisposing) return;
        lock (_initLock)
        {
            if (_initialized || IsDisposing) return;
            _initialized = true;
            var native = _lazyNative.Value;
            _isAvailable = native.IsAvailable;
            _availabilityError = native.AvailabilityError;
            if (!_isAvailable)
            {
                Logger.Warning("libmpv native library is not available: {Error}", _availabilityError);
                return;
            }

            try
            {
                _handle = native.Create();
                if (_handle == 0) throw new LibMpvException("mpv_create returned no handle.");
                Check(native.SetOptionString(_handle, "config", "no"));
                Check(native.SetOptionString(_handle, "ytdl", "no"));
                Check(native.SetOptionString(_handle, "vo", "libmpv"));
                Check(native.SetOptionString(_handle, "hwdec", "auto-safe"));
                Check(native.SetOptionString(_handle, "volume-max", "100"));
                Check(native.SetOptionString(_handle, "demuxer-max-bytes", "33554432"));
                Check(native.SetOptionString(_handle, "demuxer-max-back-bytes", "16777216"));
                TrySetOptionalOption(native, "curl-max-request-size", "10485760");
                TrySetOptionalOption(native, "stream-lavf-o", "request_size=10485760");
                Check(native.Initialize(_handle));
                Check(native.RequestLogMessages(_handle, "info"));
                Observe("time-pos", LibMpvFormat.Double);
                Observe("duration", LibMpvFormat.Double);
                Observe("pause", LibMpvFormat.Flag);
                Observe("volume", LibMpvFormat.Double);
                Observe("mute", LibMpvFormat.Flag);
                Observe("speed", LibMpvFormat.Double);
                Observe("seekable", LibMpvFormat.Flag);
                Observe("path", LibMpvFormat.String);
                Observe("sid", LibMpvFormat.Int64);
                Observe("track-list/count", LibMpvFormat.Int64);
                Observe("paused-for-cache", LibMpvFormat.Flag);
                Observe("cache-buffering-state", LibMpvFormat.Int64);
                Observe("hwdec-current", LibMpvFormat.String);
                _commandPump = Task.Run(PumpCommandsAsync);
                _eventPump = Task.Run(PumpEvents);
                Logger.Debug("LibMpvPlayer initialized successfully");
            }
            catch (Exception exception)
            {
                Logger.Error(exception, "Failed to initialize LibMpvPlayer handle or options");
                _availabilityError = DiagnosticSanitizer.Sanitize(exception.Message);
                _isAvailable = false;
                if (_handle != 0) native.Destroy(_handle);
                _handle = 0;
            }
        }
    }

    public event EventHandler? RenderRequested;
    public event EventHandler<LibMpvPlaybackState>? StateChanged;
    public event EventHandler<string>? PlaybackFailed;
    public event EventHandler<TimeSpan>? StreamDelayDetected;

    public unsafe void InitializeRenderer()
    {
        EnsureInitialized();
        if (!IsAvailable || IsDisposing) return;
        try
        {
            lock (_gate)
            {
                if (_renderContext != 0) return;
                Check(Native.CreateRenderContext(out _renderContext, _handle));
                _updateCallbackHandle = GCHandle.Alloc(this);
                Native.SetRenderUpdateCallback(_renderContext,
                    (nint)(delegate* unmanaged[Cdecl]<nint, void>)&RenderUpdateCallback,
                    GCHandle.ToIntPtr(_updateCallbackHandle));
            }

            if (!_resumeAfterRenderer) return;
            _resumeAfterRenderer = false;
            StartLoadCurrentItem();
        }
        catch (Exception exception)
        {
            PublishFailure(exception.Message);
        }
    }

    public void Load(PlaybackRequest request, AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(preferences);
        if (request.Videos.IsDefaultOrEmpty)
        {
            PublishFailure(PlaybackRequest.EmptyQueueMessage);
            return;
        }

        EnsureInitialized();
        var startIndex = request.EffectiveStartIndex;
        long generation;
        lock (_gate)
        {
            if (IsDisposing || !IsAvailable) return;
            generation = InvalidateLoadLocked();
            _request = request;
            _preferences = preferences;
            _quality = preferences.Quality.ToPersistedString();
            _playlistIndex = startIndex;
            _currentVideoId = request.Videos[startIndex].Id;
            _currentResolvedMedia = null;
            _reload = null;
            _hasRetriedExpiredCurrentItem = false;
            _lastRecoveryTimestamp = 0;
            _lastErrorMessage = null;
            _lastEmittedPosition = TimeSpan.Zero;
            _lastTimePosEmitTimestamp = 0;
            _state = _state with
            {
                PlaylistIndex = startIndex,
                Position = TimeSpan.Zero,
                Duration = TimeSpan.Zero,
                IsPaused = false,
                HasMedia = false,
                IsLoading = true,
                IsBuffering = false,
                BufferingPercent = 0,
                IsLive = false,
                SubtitleTracks = [],
                Chapters = []
            };
        }

        Logger.Information(
            "Loading playback request with {Count} item(s) at index {Index} and quality {Quality}",
            request.Videos.Length, startIndex, _quality);
        PublishState(generation);
        RequestRender();

        StartLoadCurrentItem(expectedGeneration: generation);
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

    public void AdjustVolume(double amount)
    {
        Enqueue(() => Check(Native.Command(_handle, "add", "volume",
            amount.ToString(CultureInfo.InvariantCulture))));
    }

    public void MovePlaylist(bool forward)
    {
        int targetIndex;
        lock (_gate)
        {
            if (IsDisposing || !IsAvailable || _request is null || _request.Videos.IsDefaultOrEmpty)
                return;

            targetIndex = forward ? _playlistIndex + 1 : _playlistIndex - 1;
            if (targetIndex < 0 || targetIndex >= _request.Videos.Length)
                return;
        }

        PlayPlaylistIndex(targetIndex);
    }

    public void PlayPlaylistIndex(int index)
        => PlayPlaylistIndex(index, null);

    private void PlayPlaylistIndex(int index, long? expectedGeneration)
    {
        EnsureInitialized();
        long generation;
        lock (_gate)
        {
            if (IsDisposing || !IsAvailable || _request is null ||
                index < 0 || index >= _request.Videos.Length ||
                (expectedGeneration.HasValue && expectedGeneration != _loadGeneration))
                return;

            generation = InvalidateLoadLocked();
            _playlistIndex = index;
            _currentVideoId = _request.Videos[index].Id;
            _currentResolvedMedia = null;
            _reload = null;
            _hasRetriedExpiredCurrentItem = false;
            _lastRecoveryTimestamp = 0;
            _lastErrorMessage = null;
            _lastEmittedPosition = TimeSpan.Zero;
            _lastTimePosEmitTimestamp = 0;
            _state = _state with
            {
                PlaylistIndex = index,
                Position = TimeSpan.Zero,
                Duration = TimeSpan.Zero,
                IsPaused = false,
                HasMedia = false,
                IsLoading = true,
                IsBuffering = false,
                BufferingPercent = 0,
                IsLive = false,
                SubtitleTracks = [],
                Chapters = []
            };
        }

        PublishState(generation);
        RequestRender();
        StartLoadCurrentItem(expectedGeneration: generation);
    }

    /// <summary>
    ///     Updates the active queue request without restarting playback unless the currently
    ///     playing entry was removed from the queue.
    /// </summary>
    public void UpdatePlaylistRequest(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Videos.IsDefaultOrEmpty)
        {
            Stop();
            return;
        }

        var switchToIndex = -1;
        var indexChanged = false;
        var autoAdvance = false;
        var currentIndex = -1;

        lock (_gate)
        {
            if (IsDisposing) return;

            var matchedIndex = -1;
            if (!string.IsNullOrWhiteSpace(_currentVideoId))
                for (var i = 0; i < request.Videos.Length; i++)
                    if (string.Equals(request.Videos[i].Id, _currentVideoId, StringComparison.Ordinal))
                    {
                        matchedIndex = i;
                        break;
                    }

            _request = request;
            if (matchedIndex < 0)
            {
                switchToIndex = Math.Clamp(_playlistIndex, 0, request.Videos.Length - 1);
            }
            else
            {
                indexChanged = _playlistIndex != matchedIndex;
                _playlistIndex = matchedIndex;
                currentIndex = matchedIndex;
                _state = _state with { PlaylistIndex = matchedIndex };
                autoAdvance = _preferences is { AutoAdvanceNextVideo: true } &&
                              matchedIndex + 1 < request.Videos.Length;
            }
        }

        if (switchToIndex >= 0)
        {
            PlayPlaylistIndex(switchToIndex);
            return;
        }

        if (_handle != 0 && !IsDisposing)
            Enqueue(() =>
            {
                if (!IsDisposing && _handle != 0)
                    Check(Native.SetPropertyString(_handle, "keep-open", autoAdvance ? "no" : "always"));
            });

        PreloadUpcomingVideos(request, currentIndex);
        if (indexChanged)
            PublishState();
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

    public void SetVolume(double volume)
    {
        Enqueue(() => Check(Native.SetPropertyDouble(_handle, "volume", Math.Clamp(volume, 0, 100))));
    }

    public void SetSpeed(double speed)
    {
        Enqueue(() => Check(Native.SetPropertyDouble(_handle, "speed", speed)));
    }

    public void SelectSubtitleTrack(long trackId)
    {
        Enqueue(() => Check(Native.SetPropertyString(_handle, "sid",
            trackId <= 0 ? "no" : trackId.ToString(CultureInfo.InvariantCulture))));
    }

    public void SetQuality(string quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
            throw new ArgumentException("Quality cannot be null or whitespace.", nameof(quality));
        EnsureInitialized();
        long generation;
        lock (_gate)
        {
            if (IsDisposing || !IsAvailable) return;
            _quality = quality;
            if (_request is null || _playlistIndex < 0 || _playlistIndex >= _request.Videos.Length) return;
            generation = InvalidateLoadLocked();
            if (_state.HasMedia)
            {
                var selectedSubLang = _state.SubtitleTracks.FirstOrDefault(t => t.IsSelected)?.Language ?? string.Empty;
                _reload ??= new ReloadSnapshot(_playlistIndex, _state.Position, _state.IsPaused, _state.Volume,
                    _state.Speed, selectedSubLang);
            }

            _hasRetriedExpiredCurrentItem = false;
            _lastRecoveryTimestamp = 0;
            _lastErrorMessage = null;
            _state = _state with
            {
                HasMedia = false,
                IsLoading = true,
                IsBuffering = false,
                BufferingPercent = 0,
                SubtitleTracks = [],
                Chapters = []
            };
        }

        PublishState(generation);
        RequestRender();
        StartLoadCurrentItem(expectedGeneration: generation);
    }

    public void UpdatePreferences(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        bool autoAdvance;
        bool hasActiveRequest;
        lock (_gate)
        {
            _preferences = preferences;
            hasActiveRequest = _request is not null && _playlistIndex >= 0 && _playlistIndex < _request.Videos.Length;
            autoAdvance = hasActiveRequest && preferences.AutoAdvanceNextVideo &&
                          _playlistIndex + 1 < _request!.Videos.Length;
        }

        if (hasActiveRequest && _handle != 0 && !IsDisposing)
            Enqueue(() =>
            {
                if (!IsDisposing && _handle != 0)
                    Check(Native.SetPropertyString(_handle, "keep-open", autoAdvance ? "no" : "always"));
            });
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
            PublishFailure(exception.Message);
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
            _resumeAfterRenderer = _state.HasMedia;
            if (_state.HasMedia && _request is not null)
            {
                var selectedSubLang = _state.SubtitleTracks.FirstOrDefault(t => t.IsSelected)?.Language ?? string.Empty;
                _reload ??= new ReloadSnapshot(_playlistIndex, _state.Position, _state.IsPaused, _state.Volume,
                    _state.Speed, selectedSubLang);
            }
        }

        SetPaused(true);
        Native.SetRenderUpdateCallback(renderContext, 0, 0);
        if (_updateCallbackHandle.IsAllocated) _updateCallbackHandle.Free();
        Native.FreeRenderContext(renderContext);
    }

    public void Stop()
    {
        lock (_seekGate)
        {
            _pendingSeek = null;
        }

        CancellationTokenSource? loadCts;
        lock (_gate)
        {
            if (IsDisposing || !IsAvailable) return;
            InvalidateLoadLocked();
            loadCts = _loadCts;
            _loadCts = null;
            _reload = null;
            _resumeAfterRenderer = false;
            _currentResolvedMedia = null;
            _currentVideoId = null;
            _playlistIndex = -1;
            _hasRetriedExpiredCurrentItem = false;
            _lastRecoveryTimestamp = 0;
            _lastErrorMessage = null;
            _lastEmittedPosition = TimeSpan.Zero;
            _lastTimePosEmitTimestamp = 0;
            _state = _state with
            {
                PlaylistIndex = -1,
                Position = TimeSpan.Zero,
                Duration = TimeSpan.Zero,
                IsPaused = true,
                IsSeekable = false,
                HasMedia = false,
                IsLoading = false,
                IsBuffering = false,
                BufferingPercent = 0,
                IsLive = false,
                SubtitleTracks = [],
                Chapters = []
            };
        }

        loadCts?.Cancel();
        loadCts?.Dispose();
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
                PublishFailure(exception.Message);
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
                        PublishFailure(exception.Message);
                    }

                    break;
            }
        }
    }

    internal unsafe void HandleEvent(LibMpvEvent mpvEvent)
    {
        long generation;
        // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault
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
                    _fastStartupForbidden = false;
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

    [GeneratedRegex(@"Waiting\s+(?<seconds>\d+(?:[.,]\d+)?)\s+seconds\s+for\s+the\s+stream\s+to\s+become\s+available",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StreamWaitRegex();

    // libmpv/ffmpeg report stream status as "HTTP error NNN ..." or "HTTP NNN ...".
    [GeneratedRegex(@"\A\s*HTTP(?:\s+error)?\s+(?<status>\d{3})(?:\b|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpStreamErrorRegex();

    internal static bool TryParseStreamDelay(string prefix, string text, out TimeSpan delay)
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

    private unsafe void HandleLogMessage(nint data)
    {
        if (data == 0) return;
        var message = *(LibMpvEventLogMessage*)data;
        var prefix = Marshal.PtrToStringUTF8(message.Prefix) ?? "unknown";
        var text = DiagnosticSanitizer.Sanitize(Marshal.PtrToStringUTF8(message.Text)?.TrimEnd('\r', '\n'));
        if (string.IsNullOrWhiteSpace(text)) return;

        if (TryParseStreamDelay(prefix, text, out var streamDelay))
            Dispatch(() => StreamDelayDetected?.Invoke(this, streamDelay));

        if (message.LogLevel <= LibMpvLogLevel.Error ||
            (message.LogLevel <= LibMpvLogLevel.Warn && text.Contains("ERROR", StringComparison.OrdinalIgnoreCase)))
        {
            lock (_gate)
            {
                if (IsCurrentNativeFileLocked())
                {
                    _lastErrorMessage = text;
                    // A later generic error from mpv can obscure the CDN status before EndFile.
                    if (!_fastStartupForbidden && !_state.HasMedia &&
                        _currentResolvedMedia is { UsedExperimentalFastStartup: true } &&
                        GetHttpStreamErrorStatus(text) == 403)
                        _fastStartupForbidden = true;
                }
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
                RefreshSubtitleTracks();
                return;
        }

        if (property.Format == LibMpvFormat.None || property.Data == 0)
        {
            if (name != "sid") return;
            lock (_gate)
            {
                _state = _state with
                {
                    SubtitleTracks = SelectSubtitleTrack(_state.SubtitleTracks, 0)
                };
            }

            PublishState();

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
                        SubtitleTracks = SelectSubtitleTrack(_state.SubtitleTracks, *(long*)property.Data)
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
                default:
                    return;
            }
            // A reload snapshot is immutable until HandleFileLoaded consumes it.
            // Property notifications from shutdown/reload commands must not replace
            // the state captured before the reload began.
        }

        if (shouldEmit)
            PublishState();
    }

    private void RefreshSubtitleTracks()
    {
        long generation;
        lock (_gate)
        {
            if (!_state.HasMedia) return;
            generation = _loadGeneration;
        }

        var tracks = ReadSubtitleTracks();
        lock (_gate)
        {
            if (!_state.HasMedia || generation != _loadGeneration) return;
            _state = _state with { SubtitleTracks = tracks };
        }

        PublishState();
    }

    internal void HandleFileLoaded(long? expectedGeneration = null)
    {
        _lastReportedHwdec = null;
        var subtitleTracks = ReadSubtitleTracks();
        var chapters = ReadChapters();
        ResolvedMedia? resolvedMedia;
        AppPreferences? preferences;
        ReloadSnapshot? reload;
        long generation;
        lock (_gate)
        {
            if (expectedGeneration.HasValue && expectedGeneration != _loadGeneration)
                return;

            resolvedMedia = _currentResolvedMedia;
            preferences = _preferences;
            generation = Volatile.Read(ref _loadGeneration);
            _state = _state with
            {
                HasMedia = true,
                IsLive = resolvedMedia?.IsLive ?? false,
                SubtitleTracks = subtitleTracks,
                Chapters = chapters
            };

            if (_reload is not null &&
                (_reload.PlaylistIndex < 0 || _reload.PlaylistIndex == _state.PlaylistIndex ||
                 _state.PlaylistIndex < 0))
            {
                reload = _reload;
                _reload = null;
            }
            else
            {
                reload = null;
            }
        }

        var subtitlesToAdd = resolvedMedia?.Subtitles;
        if (reload is not null || subtitlesToAdd is { Count: > 0 })
        {
            var preferredSubLang = preferences is { SubtitlesEnabled: true }
                ? reload?.SelectedSubtitleLanguage ?? preferences.PreferredSubtitleLanguage
                : null;
            Enqueue(() =>
            {
                if (IsDisposing || _handle == 0 || generation != Volatile.Read(ref _loadGeneration))
                    return;

                if (subtitlesToAdd is { Count: > 0 })
                {
                    // mpv opens these URLs off-thread and aborts the adds when playback ends.
                    var selectedIndex = FindPreferredSubtitleIndex(subtitlesToAdd, preferredSubLang);
                    for (var i = 0; i < subtitlesToAdd.Count; i++)
                    {
                        var sub = subtitlesToAdd[i];
                        if (string.IsNullOrWhiteSpace(sub.Url)) continue;
                        var flag = i == selectedIndex ? "select" : "auto";
                        var title = string.IsNullOrWhiteSpace(sub.DisplayName) ? sub.LanguageCode : sub.DisplayName;
                        try
                        {
                            Check(Native.Command(_handle, "async", "sub-add", sub.Url, flag, title,
                                sub.LanguageCode));
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning(ex, "Failed to add subtitle track {Language} ({Label})",
                                sub.LanguageCode, title);
                        }
                    }
                }

                if (reload is not null)
                {
                    Check(Native.SetPropertyDouble(_handle, "volume", reload.Volume));
                    Check(Native.SetPropertyDouble(_handle, "speed", reload.Speed));
                    Check(Native.Command(_handle, "seek",
                        reload.Position.TotalSeconds.ToString(CultureInfo.InvariantCulture), "absolute+exact"));
                    Check(Native.SetPropertyFlag(_handle, "pause", reload.IsPaused));
                }
            });
        }

        PublishState(generation);
        LogHardwareDecodingStatus();
    }

    private void HandleEndFile(LibMpvEventEndFile endFile)
    {
        int? nextIndex = null;
        string? detail = null;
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
                    break;
                case LibMpvEndFileReason.Eof when _request is { } req &&
                                                   _preferences is { AutoAdvanceNextVideo: true } &&
                                                   _playlistIndex >= 0 &&
                                                   _playlistIndex + 1 < req.Videos.Length:
                    nextIndex = _playlistIndex + 1;
                    break;
                case LibMpvEndFileReason.Error:
                    detail = _lastErrorMessage;
                    break;
            }
        }

        if (nextIndex is { } idx)
            PlayPlaylistIndex(idx, generation);
        if (endFile.Reason != LibMpvEndFileReason.Error) return;

        if (string.IsNullOrWhiteSpace(detail))
            detail = Native.ErrorString(endFile.Error);
        if (!TryRecoverExpiredStream(detail, generation))
            FailLoadGeneration(generation, detail);
    }

    private bool IsCurrentNativeFileLocked() =>
        _playingEntryId.HasValue && _playingEntryId == _submittedEntryId &&
        _submittedGeneration == _loadGeneration;

    private long InvalidateLoadLocked()
    {
        var generation = _loadGeneration + 1;
        Volatile.Write(ref _loadGeneration, generation);
        return generation;
    }

    private void StartLoadCurrentItem(
        MediaResolutionMode mode = MediaResolutionMode.Standard,
        TimeSpan? initialDelay = null,
        long? expectedGeneration = null)
    {
        PlaybackRequest request;
        int targetIndex;
        string quality;
        AppPreferences preferences;
        CancellationToken token;
        long generation;

        lock (_gate)
        {
            if (IsDisposing || !IsAvailable || _request is null || _preferences is null ||
                _playlistIndex < 0 || _playlistIndex >= _request.Videos.Length ||
                (expectedGeneration.HasValue && expectedGeneration != _loadGeneration))
                return;

            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            token = _loadCts.Token;
            generation = expectedGeneration ?? InvalidateLoadLocked();

            request = _request;
            targetIndex = _playlistIndex;
            quality = _quality;
            preferences = _preferences;
        }

        PreloadUpcomingVideos(request, targetIndex);
        _ = Task.Run(() => ResolveAndLoadItemAsync(
            request, targetIndex, quality, preferences, mode, initialDelay, generation, token));
    }

    private async Task ResolveAndLoadItemAsync(
        PlaybackRequest request,
        int targetIndex,
        string quality,
        AppPreferences preferences,
        MediaResolutionMode mode,
        TimeSpan? initialDelay,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested ||
                generation != Volatile.Read(ref _loadGeneration) ||
                IsDisposing)
                return;

            if (initialDelay is { } retryDelay && retryDelay > TimeSpan.Zero)
            {
                await WaitForStreamAvailabilityAsync(retryDelay, generation, cancellationToken)
                    .ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested ||
                    generation != Volatile.Read(ref _loadGeneration) ||
                    IsDisposing)
                    return;
            }

            var video = request.Videos[targetIndex];

            if (!string.IsNullOrWhiteSpace(video.LocalFilePath))
            {
                if (!Path.IsPathFullyQualified(video.LocalFilePath))
                {
                    FailLoadGeneration(generation, "Local playback path must be an absolute path.");
                    return;
                }

                Enqueue(() => ApplyStreamToMpv(
                    generation,
                    video.LocalFilePath,
                    null,
                    null,
                    preferences.SubtitlesEnabled));
                return;
            }

            if (string.IsNullOrWhiteSpace(video.Id) || !PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
            {
                FailLoadGeneration(generation, "No playable URL is available.");
                return;
            }

            if (_mediaResolver is null)
            {
                FailLoadGeneration(generation, "No media resolver is configured for embedded playback.");
                return;
            }

            var result = await (mode == MediaResolutionMode.Stock
                    ? _mediaResolver.ResolveStockMediaAsync(video.Id, quality, cancellationToken)
                    : _mediaResolver.ResolveMediaAsync(
                        video.Id, quality, mode == MediaResolutionMode.Refresh, cancellationToken))
                .ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested ||
                generation != Volatile.Read(ref _loadGeneration) ||
                IsDisposing)
                return;

            if (result is YouTubeMediaResolutionResult.Success(var media) &&
                mode == MediaResolutionMode.Standard &&
                IsExpiringSoon(media.ExpiresAt))
            {
                var refreshed = await _mediaResolver
                    .ResolveMediaAsync(video.Id, quality, true, cancellationToken)
                    .ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested ||
                    generation != Volatile.Read(ref _loadGeneration) ||
                    IsDisposing)
                    return;

                if (refreshed is YouTubeMediaResolutionResult.Success(var freshMedia))
                    media = freshMedia;
                else if (refreshed is YouTubeMediaResolutionResult.Failure(var refreshError) &&
                         IsExpired(media.ExpiresAt))
                {
                    FailLoadGeneration(generation, refreshError);
                    return;
                }

                result = new YouTubeMediaResolutionResult.Success(media);
            }

            if (result is YouTubeMediaResolutionResult.Failure(var statusMessage))
            {
                FailLoadGeneration(generation, statusMessage);
                return;
            }

            if (result is not YouTubeMediaResolutionResult.Success(var resolved) ||
                string.IsNullOrWhiteSpace(resolved.VideoUrl) ||
                !Uri.TryCreate(resolved.VideoUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                FailLoadGeneration(generation, "Resolved stream URL is invalid.");
                return;
            }

            lock (_gate)
            {
                if (IsDisposing || generation != Volatile.Read(ref _loadGeneration))
                    return;

                _currentResolvedMedia = resolved;
                _state = _state with { IsLive = resolved.IsLive };
            }

            if (resolved.AvailableAt is { } availableAt)
            {
                var availabilityDelay = availableAt - DateTimeOffset.UtcNow;
                if (availabilityDelay > TimeSpan.Zero)
                {
                    Logger.Information(
                        "Waiting {DelaySeconds:0.0}s for YouTube stream {VideoId} availability timestamp",
                        availabilityDelay.TotalSeconds, video.Id);
                    await WaitForStreamAvailabilityAsync(availabilityDelay, generation, cancellationToken)
                        .ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested ||
                        generation != Volatile.Read(ref _loadGeneration) ||
                        IsDisposing)
                        return;
                }
            }

            Logger.Debug(
                "Loading YouTube stream {VideoId}; ClientProfile: {ClientProfile}; ExperimentalFastStartup: {ExperimentalFastStartup}",
                video.Id, resolved.ClientProfile, resolved.UsedExperimentalFastStartup);

            Enqueue(() => ApplyStreamToMpv(
                generation,
                resolved.VideoUrl,
                resolved.AudioUrl,
                resolved.UserAgent,
                false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!IsDisposing && generation == Volatile.Read(ref _loadGeneration))
                FailLoadGeneration(generation, exception.Message);
        }
    }

    private void ApplyStreamToMpv(
        long generation,
        string videoUrl,
        string? audioUrl,
        string? userAgent,
        bool autoSelectSubtitles)
    {
        if (IsDisposing || _handle == 0 || generation != Volatile.Read(ref _loadGeneration))
            return;

        try
        {
            Check(Native.SetPropertyString(_handle, "user-agent",
                string.IsNullOrWhiteSpace(userAgent) ? "libmpv" : userAgent));
            Check(Native.Command(_handle, "change-list", "audio-files", "clr", string.Empty));
            if (!string.IsNullOrWhiteSpace(audioUrl))
                Check(Native.Command(_handle, "change-list", "audio-files", "append", audioUrl));
            Check(Native.SetPropertyString(_handle, "sid", autoSelectSubtitles ? "auto" : "no"));
            Check(Native.SetPropertyFlag(_handle, "pause", false));
            lock (_gate)
            {
                if (IsDisposing || generation != _loadGeneration) return;
                var autoAdvance = _preferences is { AutoAdvanceNextVideo: true } &&
                                  _request is not null && _playlistIndex >= 0 &&
                                  _playlistIndex + 1 < _request.Videos.Length;
                Check(Native.SetPropertyString(_handle, "keep-open", autoAdvance ? "no" : "always"));

                // loadfile replace updates the playlist synchronously. StartFile tells us when
                // mpv actually switches to that entry; older events may still be queued.
                Check(Native.Command(_handle, "loadfile", videoUrl, "replace"));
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

    private void FailLoadGeneration(long generation, string detail)
    {
        var shouldPublish = false;
        lock (_gate)
        {
            if (!IsDisposing && generation == Volatile.Read(ref _loadGeneration))
            {
                _state = _state with { IsLoading = false, HasMedia = false };
                shouldPublish = true;
            }
        }

        if (!shouldPublish) return;
        PublishState(generation);
        RequestRender();
        PublishFailure(detail, generation);
    }

    private bool TryRecoverExpiredStream(string detail, long generation)
    {
        string videoId;
        MediaResolutionMode mode;
        TimeSpan? retryDelay = null;
        lock (_gate)
        {
            if (IsDisposing || generation != _loadGeneration ||
                !IsAvailable || _mediaResolver is null || _request is null ||
                _playlistIndex < 0 || _playlistIndex >= _request.Videos.Length)
                return false;

            var current = _request.Videos[_playlistIndex];
            if (!string.IsNullOrWhiteSpace(current.LocalFilePath) ||
                !PlaybackRequest.LooksLikeYouTubeVideoId(current.Id))
                return false;

            if (!CanAttemptExpiredRecoveryLocked())
                return false;

            mode = !_state.HasMedia && _currentResolvedMedia is { UsedExperimentalFastStartup: true } &&
                   (_fastStartupForbidden || GetHttpStreamErrorStatus(detail) == 403)
                ? MediaResolutionMode.Stock
                : MediaResolutionMode.Refresh;
            if (mode == MediaResolutionMode.Refresh && !IsRecoverableStreamError(detail, _currentResolvedMedia))
                return false;

            if (mode == MediaResolutionMode.Refresh && !IsExpiringSoon(_currentResolvedMedia?.ExpiresAt))
            {
                if (_currentResolvedMedia?.AvailableAt is { } availableAt &&
                    availableAt > DateTimeOffset.UtcNow)
                {
                    retryDelay = availableAt - DateTimeOffset.UtcNow;
                }
                else if (!_state.HasMedia && _freshStreamRetryDelay > TimeSpan.Zero)
                {
                    retryDelay = _freshStreamRetryDelay;
                }
            }

            generation = InvalidateLoadLocked();
            _hasRetriedExpiredCurrentItem = true;
            _lastRecoveryTimestamp = Stopwatch.GetTimestamp();
            _lastErrorMessage = null;
            videoId = current.Id;

            var selectedSubLang = _state.SubtitleTracks.FirstOrDefault(t => t.IsSelected)?.Language ?? string.Empty;
            _reload ??= new ReloadSnapshot(_playlistIndex, _state.Position, _state.IsPaused, _state.Volume,
                _state.Speed, selectedSubLang);
            _state = _state with
            {
                HasMedia = false,
                IsLoading = true,
                IsBuffering = false,
                BufferingPercent = 0
            };
        }

        Logger.Warning(
            "Stream playback failed ({Detail}); resolving {Mode} URLs for {VideoId} (delay: {DelayMs}ms)",
            DiagnosticSanitizer.Sanitize(detail), mode, videoId, (int)(retryDelay?.TotalMilliseconds ?? 0));
        // Stock resolution bypasses the cache; also discard the rejected manifest for future normal loads.
        _mediaResolver!.Invalidate(videoId);
        PublishState(generation);
        StartLoadCurrentItem(mode, retryDelay, generation);
        return true;
    }

    private async Task WaitForStreamAvailabilityAsync(
        TimeSpan delay,
        long generation,
        CancellationToken cancellationToken)
    {
        var boundedDelay = delay > MaxStreamAvailabilityDelay ? MaxStreamAvailabilityDelay : delay;
        if (boundedDelay <= TimeSpan.Zero ||
            cancellationToken.IsCancellationRequested ||
            generation != Volatile.Read(ref _loadGeneration) ||
            IsDisposing)
            return;

        Dispatch(() => StreamDelayDetected?.Invoke(this, boundedDelay));

        await (_streamAvailabilityWait?.Invoke(boundedDelay, cancellationToken) ??
               Task.Delay(boundedDelay, cancellationToken)).ConfigureAwait(false);
    }

    private bool CanAttemptExpiredRecoveryLocked()
    {
        if (!_hasRetriedExpiredCurrentItem)
            return true;

        return _state.HasMedia &&
               _lastRecoveryTimestamp != 0 &&
               Stopwatch.GetElapsedTime(_lastRecoveryTimestamp).TotalSeconds >= 10;
    }

    internal static bool IsRecoverableStreamError(string? detail, ResolvedMedia? media) =>
        IsExpiringSoon(media?.ExpiresAt) || GetHttpStreamErrorStatus(detail) is 403 or 404 or 410;

    private static int? GetHttpStreamErrorStatus(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return null;

        var match = HttpStreamErrorRegex().Match(detail);
        return match.Success && int.TryParse(match.Groups["status"].ValueSpan, out var status)
            ? status
            : null;
    }

    private static bool IsExpiringSoon(DateTimeOffset? expiresAt)
    {
        return expiresAt is { } exp && exp <= DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
    }

    private static bool IsExpired(DateTimeOffset? expiresAt)
    {
        return expiresAt is { } exp && exp <= DateTimeOffset.UtcNow;
    }

    private void PreloadUpcomingVideos(PlaybackRequest request, int currentIndex)
    {
        if (_mediaResolver is null || request.Videos.IsDefaultOrEmpty)
            return;

        var start = Math.Max(0, currentIndex + 1);
        if (start >= request.Videos.Length)
            return;

        var upcomingIds = new List<string>();
        for (var i = start; i < request.Videos.Length; i++)
        {
            var video = request.Videos[i];
            if (string.IsNullOrWhiteSpace(video.LocalFilePath) &&
                PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
                upcomingIds.Add(video.Id);
        }

        if (upcomingIds.Count > 0)
            _mediaResolver.PreloadUpcoming(upcomingIds);
    }

    private List<LibMpvSubtitleTrack> ReadSubtitleTracks()
    {
        var trackListJson = Native.GetPropertyString(_handle, "track-list");
        if (string.IsNullOrWhiteSpace(trackListJson)) return ReadSubtitleTracksLegacy();
        try
        {
            using var doc = JsonDocument.Parse(trackListJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var selectedTrackId = long.TryParse(Native.GetPropertyString(_handle, "sid"),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : 0;

                var subtitleTracks = new List<LibMpvSubtitleTrack>();
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    var type = element.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                    if (!string.Equals(type, "sub", StringComparison.Ordinal) ||
                        !element.TryGetProperty("id", out var idProp) ||
                        !idProp.TryGetInt64(out var trackId))
                        continue;

                    var title = element.TryGetProperty("title", out var titleProp)
                        ? titleProp.GetString()
                        : element.TryGetProperty("metadata", out var meta) &&
                          meta.TryGetProperty("title", out var metaTitle)
                            ? metaTitle.GetString()
                            : null;

                    var language = element.TryGetProperty("lang", out var langProp)
                        ? langProp.GetString()
                        : element.TryGetProperty("metadata", out var meta2) &&
                          meta2.TryGetProperty("language", out var metaLang)
                            ? metaLang.GetString()
                            : null;

                    var isSelected = (element.TryGetProperty("selected", out var selProp) &&
                                      (selProp.ValueKind == JsonValueKind.True ||
                                       (selProp.ValueKind == JsonValueKind.String && string.Equals(selProp.GetString(),
                                           "yes", StringComparison.OrdinalIgnoreCase)))) ||
                                     trackId == selectedTrackId;

                    var label = string.IsNullOrWhiteSpace(title)
                        ? language
                        : string.IsNullOrWhiteSpace(language) ||
                          string.Equals(title, language, StringComparison.OrdinalIgnoreCase)
                            ? title
                            : $"{title} ({language})";

                    subtitleTracks.Add(new LibMpvSubtitleTrack(trackId, language ?? label ?? $"Subtitle {trackId}",
                        label ?? $"Subtitle {trackId}", isSelected));
                }

                return subtitleTracks;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to parse subtitle track-list JSON from libmpv");
        }

        return ReadSubtitleTracksLegacy();
    }

    private List<LibMpvSubtitleTrack> ReadSubtitleTracksLegacy()
    {
        if (!int.TryParse(Native.GetPropertyString(_handle, "track-list/count"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var trackCount) ||
            trackCount <= 0)
            return [];

        var selectedTrackId = long.TryParse(Native.GetPropertyString(_handle, "sid"),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
        var subtitleTracks = new List<LibMpvSubtitleTrack>();
        for (var index = 0; index < trackCount; index++)
        {
            var propertyPrefix = $"track-list/{index}";
            if (!string.Equals(Native.GetPropertyString(_handle, $"{propertyPrefix}/type"), "sub",
                    StringComparison.Ordinal) ||
                !long.TryParse(Native.GetPropertyString(_handle, $"{propertyPrefix}/id"),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var trackId))
                continue;

            var title = Native.GetPropertyString(_handle, $"{propertyPrefix}/title");
            var language = Native.GetPropertyString(_handle, $"{propertyPrefix}/lang");
            var label = string.IsNullOrWhiteSpace(title)
                ? language
                : string.IsNullOrWhiteSpace(language) ||
                  string.Equals(title, language, StringComparison.OrdinalIgnoreCase)
                    ? title
                    : $"{title} ({language})";
            subtitleTracks.Add(new LibMpvSubtitleTrack(trackId, language ?? label ?? $"Subtitle {trackId}",
                label ?? $"Subtitle {trackId}", trackId == selectedTrackId));
        }

        return subtitleTracks;
    }

    private List<LibMpvChapter> ReadChapters()
    {
        if (!int.TryParse(Native.GetPropertyString(_handle, "chapter-list/count"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var chapterCount) ||
            chapterCount <= 0)
            return [];

        var chapters = new List<LibMpvChapter>(chapterCount);
        for (var index = 0; index < chapterCount; index++)
        {
            var propertyPrefix = $"chapter-list/{index}";
            if (!double.TryParse(Native.GetPropertyString(_handle, $"{propertyPrefix}/time"),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
                continue;

            var title = Native.GetPropertyString(_handle, $"{propertyPrefix}/title");
            chapters.Add(new LibMpvChapter(TimeSpan.FromSeconds(seconds),
                string.IsNullOrWhiteSpace(title) ? $"Chapter {index + 1}" : title));
        }

        return chapters;
    }

    public PlaybackStats? GetPlaybackStats(bool includeTracks = true)
    {
        EnsureInitialized();
        if (!IsAvailable || IsDisposing || _handle == 0) return null;
        lock (_gate)
        {
            if (_handle == 0 || !_state.HasMedia) return null;
        }

        try
        {
            // 1. File / Stream
            var mediaTitle = Native.GetPropertyString(_handle, "media-title") ??
                             _request?.Videos.FirstOrDefault()?.Title;
            var fileFormat = Native.GetPropertyString(_handle, "file-format");
            var demuxer = Native.GetPropertyString(_handle, "demuxer");
            var path = Native.GetPropertyString(_handle, "path") ??
                       Native.GetPropertyString(_handle, "stream-open-filename");
            var fileSizeStr = Native.GetPropertyString(_handle, "file-size");
            long? fileSize = long.TryParse(fileSizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fs)
                ? fs
                : null;

            // 2. Video
            var videoCodec = Native.GetPropertyString(_handle, "video-codec") ??
                             Native.GetPropertyString(_handle, "video-format");
            var videoDecoder = Native.GetPropertyString(_handle, "video-decoder-name") ??
                               Native.GetPropertyString(_handle, "video-codec");
            var hwdec = Native.GetPropertyString(_handle, "hwdec-current") ??
                        Native.GetPropertyString(_handle, "hwdec-active");

            var vwStr = Native.GetPropertyString(_handle, "video-params/w");
            var vhStr = Native.GetPropertyString(_handle, "video-params/h");
            int? videoWidth = int.TryParse(vwStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vw)
                ? vw
                : null;
            int? videoHeight = int.TryParse(vhStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vh)
                ? vh
                : null;

            var dwStr = Native.GetPropertyString(_handle, "dwidth") ??
                        Native.GetPropertyString(_handle, "video-params/dw");
            var dhStr = Native.GetPropertyString(_handle, "dheight") ??
                        Native.GetPropertyString(_handle, "video-params/dh");
            int? displayWidth = int.TryParse(dwStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dw)
                ? dw
                : null;
            int? displayHeight = int.TryParse(dhStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dh)
                ? dh
                : null;

            var aspectStr = Native.GetPropertyString(_handle, "video-params/aspect");
            double? aspect =
                double.TryParse(aspectStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var asp) &&
                !double.IsNaN(asp)
                    ? asp
                    : null;

            var contFpsStr = Native.GetPropertyString(_handle, "container-fps");
            double? containerFps =
                double.TryParse(contFpsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var cfps) &&
                !double.IsNaN(cfps)
                    ? cfps
                    : null;

            var estFpsStr = Native.GetPropertyString(_handle, "estimated-vf-fps");
            double? estimatedFps =
                double.TryParse(estFpsStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var efps) &&
                !double.IsNaN(efps)
                    ? efps
                    : null;

            var vBitrateStr = Native.GetPropertyString(_handle, "video-bitrate");
            double? videoBitrate =
                double.TryParse(vBitrateStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var vbr) &&
                !double.IsNaN(vbr)
                    ? vbr
                    : null;

            var pixelFormat = Native.GetPropertyString(_handle, "video-params/pixelformat");
            var colorMatrix = Native.GetPropertyString(_handle, "video-params/colormatrix");
            var colorLevels = Native.GetPropertyString(_handle, "video-params/colorlevels");
            var primaries = Native.GetPropertyString(_handle, "video-params/primaries");
            var gamma = Native.GetPropertyString(_handle, "video-params/gamma");

            // 3. Audio
            var audioCodec = Native.GetPropertyString(_handle, "audio-codec-name") ??
                             Native.GetPropertyString(_handle, "audio-codec") ??
                             Native.GetPropertyString(_handle, "audio-format");
            var audioDecoder = Native.GetPropertyString(_handle, "audio-decoder-name") ?? audioCodec;

            var sampleRateStr = Native.GetPropertyString(_handle, "audio-params/samplerate");
            int? sampleRate =
                int.TryParse(sampleRateStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sr) ? sr : null;

            var channelCountStr = Native.GetPropertyString(_handle, "audio-params/channel-count");
            int? channelCount =
                int.TryParse(channelCountStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cc)
                    ? cc
                    : null;

            var channels = Native.GetPropertyString(_handle, "audio-params/channels");
            var audioFormat = Native.GetPropertyString(_handle, "audio-params/format");

            var aBitrateStr = Native.GetPropertyString(_handle, "audio-bitrate");
            double? audioBitrate =
                double.TryParse(aBitrateStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var abr) &&
                !double.IsNaN(abr)
                    ? abr
                    : null;

            // 4. Performance & Sync
            var dropCountStr = Native.GetPropertyString(_handle, "frame-drop-count") ??
                               Native.GetPropertyString(_handle, "decoder-frame-drop-count");
            long? dropCount =
                long.TryParse(dropCountStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dc) ? dc : null;

            var voDropCountStr = Native.GetPropertyString(_handle, "vo-drop-frame-count");
            long? voDropCount =
                long.TryParse(voDropCountStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vdc)
                    ? vdc
                    : null;

            var mistimedStr = Native.GetPropertyString(_handle, "mistimed-frame-count");
            long? mistimed = long.TryParse(mistimedStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mt)
                ? mt
                : null;

            var vsyncRatioStr = Native.GetPropertyString(_handle, "vsync-ratio");
            double? vsyncRatio =
                double.TryParse(vsyncRatioStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var vr) &&
                !double.IsNaN(vr)
                    ? vr
                    : null;

            var avsyncStr = Native.GetPropertyString(_handle, "avsync");
            double? avsync =
                double.TryParse(avsyncStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var avs) &&
                !double.IsNaN(avs)
                    ? avs
                    : null;

            var cacheDurStr = Native.GetPropertyString(_handle, "demuxer-cache-duration");
            double? cacheDuration =
                double.TryParse(cacheDurStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var cd) &&
                !double.IsNaN(cd)
                    ? cd
                    : null;

            var cacheBytesStr = Native.GetPropertyString(_handle, "demuxer-cache-state/bytes");
            long? cacheBytes =
                long.TryParse(cacheBytesStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cb)
                    ? cb
                    : null;

            // 5. Playback
            var percentStr = Native.GetPropertyString(_handle, "percent-pos");
            double? percent =
                double.TryParse(percentStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var pp) &&
                !double.IsNaN(pp)
                    ? pp
                    : null;

            LibMpvPlaybackState stateSnapshot;
            lock (_gate)
            {
                stateSnapshot = _state;
            }

            var selectedSub = stateSnapshot.SubtitleTracks.FirstOrDefault(t => t.IsSelected)?.Label;
            var selectedAudio = Native.GetPropertyString(_handle, "current-tracks/audio/title") ??
                                Native.GetPropertyString(_handle, "current-tracks/audio/lang");

            // 6. Tracks
            var tracks = includeTracks ? ReadAllTracks() : [];

            // 7. Engine
            var mpvVersion = _mpvVersion ??= Native.GetPropertyString(_handle, "mpv-version");
            var ffmpegVersion = _ffmpegVersion ??= Native.GetPropertyString(_handle, "ffmpeg-version");

            return new PlaybackStats(
                mediaTitle,
                fileFormat,
                demuxer,
                path,
                fileSize,
                videoCodec,
                videoDecoder,
                hwdec,
                videoWidth,
                videoHeight,
                displayWidth,
                displayHeight,
                aspect,
                containerFps,
                estimatedFps,
                videoBitrate,
                pixelFormat,
                colorMatrix,
                colorLevels,
                primaries,
                gamma,
                audioCodec,
                audioDecoder,
                sampleRate,
                channelCount,
                channels,
                audioFormat,
                audioBitrate,
                dropCount,
                voDropCount,
                mistimed,
                vsyncRatio,
                avsync,
                cacheDuration,
                cacheBytes,
                stateSnapshot.Position,
                stateSnapshot.Duration,
                percent,
                stateSnapshot.Speed,
                stateSnapshot.Volume,
                stateSnapshot.IsMuted,
                stateSnapshot.IsPaused,
                selectedSub,
                selectedAudio,
                tracks,
                mpvVersion,
                ffmpegVersion,
                "libmpv (OpenGL)");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to query playback stats from libmpv");
            return null;
        }
    }

    private List<PlaybackStatsTrack> ReadAllTracks()
    {
        var trackListJson = Native.GetPropertyString(_handle, "track-list");
        if (string.IsNullOrWhiteSpace(trackListJson)) return ReadAllTracksLegacy();
        try
        {
            using var doc = JsonDocument.Parse(trackListJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var tracks = new List<PlaybackStatsTrack>(doc.RootElement.GetArrayLength());
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    if (!element.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out var id))
                        continue;

                    var type = element.TryGetProperty("type", out var typeProp)
                        ? typeProp.GetString() ?? "unknown"
                        : "unknown";

                    var title = element.TryGetProperty("title", out var titleProp)
                        ? titleProp.GetString()
                        : element.TryGetProperty("metadata", out var meta) &&
                          meta.TryGetProperty("title", out var metaTitle)
                            ? metaTitle.GetString()
                            : null;

                    var lang = element.TryGetProperty("lang", out var langProp)
                        ? langProp.GetString()
                        : element.TryGetProperty("metadata", out var meta2) &&
                          meta2.TryGetProperty("language", out var metaLang)
                            ? metaLang.GetString()
                            : null;

                    var codec = element.TryGetProperty("codec", out var codecProp) ? codecProp.GetString() : null;

                    int? w = element.TryGetProperty("demux-w", out var wProp) && wProp.TryGetInt32(out var tw)
                        ? tw
                        : null;
                    int? h = element.TryGetProperty("demux-h", out var hProp) && hProp.TryGetInt32(out var th)
                        ? th
                        : null;
                    double? fps = element.TryGetProperty("demux-fps", out var fpsProp) &&
                                  fpsProp.TryGetDouble(out var tfps)
                        ? tfps
                        : null;
                    int? sr = element.TryGetProperty("demux-samplerate", out var srProp) &&
                              srProp.TryGetInt32(out var tsr)
                        ? tsr
                        : null;
                    var ch = element.TryGetProperty("demux-channels", out var chProp) ? chProp.GetString() : null;
                    double? br = element.TryGetProperty("demux-bitrate", out var brProp) &&
                                 brProp.TryGetDouble(out var tbr)
                        ? tbr
                        : null;

                    var isSelected = element.TryGetProperty("selected", out var selProp) &&
                                     (selProp.ValueKind == JsonValueKind.True ||
                                      (selProp.ValueKind == JsonValueKind.String && string.Equals(selProp.GetString(),
                                          "yes", StringComparison.OrdinalIgnoreCase)));

                    var isDefault = element.TryGetProperty("default", out var defProp) &&
                                    (defProp.ValueKind == JsonValueKind.True ||
                                     (defProp.ValueKind == JsonValueKind.String && string.Equals(defProp.GetString(),
                                         "yes", StringComparison.OrdinalIgnoreCase)));

                    tracks.Add(new PlaybackStatsTrack(id, type, title, lang, codec, w, h, fps, sr, ch, br,
                        isSelected, isDefault));
                }

                return tracks;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to parse track-list JSON from libmpv");
        }

        return ReadAllTracksLegacy();
    }

    private List<PlaybackStatsTrack> ReadAllTracksLegacy()
    {
        if (!int.TryParse(Native.GetPropertyString(_handle, "track-list/count"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var trackCount) ||
            trackCount <= 0)
            return [];

        var tracks = new List<PlaybackStatsTrack>(trackCount);
        for (var i = 0; i < trackCount; i++)
        {
            var prefix = $"track-list/{i}";
            var type = Native.GetPropertyString(_handle, $"{prefix}/type") ?? "unknown";
            if (!long.TryParse(Native.GetPropertyString(_handle, $"{prefix}/id"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var id))
                continue;

            var title = Native.GetPropertyString(_handle, $"{prefix}/title");
            var lang = Native.GetPropertyString(_handle, $"{prefix}/lang");
            var codec = Native.GetPropertyString(_handle, $"{prefix}/codec");

            int? w = int.TryParse(Native.GetPropertyString(_handle, $"{prefix}/demux-w"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var tw)
                ? tw
                : null;
            int? h = int.TryParse(Native.GetPropertyString(_handle, $"{prefix}/demux-h"), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var th)
                ? th
                : null;
            double? fps = double.TryParse(Native.GetPropertyString(_handle, $"{prefix}/demux-fps"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var tfps)
                ? tfps
                : null;
            int? sr = int.TryParse(Native.GetPropertyString(_handle, $"{prefix}/demux-samplerate"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var tsr)
                ? tsr
                : null;
            var ch = Native.GetPropertyString(_handle, $"{prefix}/demux-channels");
            double? br = double.TryParse(Native.GetPropertyString(_handle, $"{prefix}/demux-bitrate"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var tbr)
                ? tbr
                : null;

            var isSelected = string.Equals(Native.GetPropertyString(_handle, $"{prefix}/selected"), "yes",
                StringComparison.OrdinalIgnoreCase);
            var isDefault = string.Equals(Native.GetPropertyString(_handle, $"{prefix}/default"), "yes",
                StringComparison.OrdinalIgnoreCase);

            tracks.Add(new PlaybackStatsTrack(id, type, title, lang, codec, w, h, fps, sr, ch, br, isSelected,
                isDefault));
        }

        return tracks;
    }

    private static LibMpvSubtitleTrack[] SelectSubtitleTrack(
        IReadOnlyList<LibMpvSubtitleTrack> tracks, long selectedTrackId)
    {
        return [.. tracks.Select(track => track with { IsSelected = track.Id == selectedTrackId })];
    }

    private static int FindPreferredSubtitleIndex(
        IReadOnlyList<ResolvedSubtitleTrack> subtitles,
        string? preferredLanguage)
    {
        if (subtitles.Count == 0 || string.IsNullOrWhiteSpace(preferredLanguage))
            return -1;

        var trimmed = preferredLanguage.Trim();
        for (var i = 0; i < subtitles.Count; i++)
            if (!subtitles[i].IsAutoGenerated && SubtitleLanguageMatches(subtitles[i].LanguageCode, trimmed))
                return i;

        for (var i = 0; i < subtitles.Count; i++)
            if (SubtitleLanguageMatches(subtitles[i].LanguageCode, trimmed))
                return i;

        return -1;
    }

    private static bool SubtitleLanguageMatches(string? language, string preferredLanguage)
    {
        if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(preferredLanguage))
            return false;
        if (string.Equals(language, preferredLanguage, StringComparison.OrdinalIgnoreCase))
            return true;

        var langSep = language.IndexOfAny(['-', '_']);
        var prefSep = preferredLanguage.IndexOfAny(['-', '_']);
        return language.AsSpan(0, langSep < 0 ? language.Length : langSep)
            .Equals(preferredLanguage.AsSpan(0, prefSep < 0 ? preferredLanguage.Length : prefSep),
                StringComparison.OrdinalIgnoreCase);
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
        if (!IsDisposing && !_commands.Writer.TryWrite(action)) PublishFailure("The embedded player is shutting down.");
    }

    private void PublishState(long? generation = null)
    {
        LibMpvPlaybackState snapshot;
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

    private void PublishFailure(string detail, long? generation = null)
    {
        var sanitized = DiagnosticSanitizer.Sanitize(detail);
        Logger.Error("LibMpv playback failure: {Detail}", sanitized);
        Dispatch(() =>
        {
            if (!generation.HasValue || generation == Volatile.Read(ref _loadGeneration))
                PlaybackFailed?.Invoke(this, sanitized);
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
        if (result < 0) throw new LibMpvException(Native.ErrorString(result));
    }

    private static TimeSpan ToTimeSpan(double seconds)
    {
        return seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(seconds);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RenderUpdateCallback(nint context)
    {
        try
        {
            if (GCHandle.FromIntPtr(context).Target is LibMpvPlayer { IsDisposing: false } player)
                player.RequestRender();
        }
        catch
        {
        }
    }

    private enum MediaResolutionMode
    {
        Standard,
        Refresh,
        Stock
    }

    private sealed record ReloadSnapshot(
        int PlaylistIndex,
        TimeSpan Position,
        bool IsPaused,
        double Volume,
        double Speed,
        string? SelectedSubtitleLanguage = null);

    private sealed class LibMpvException(string message) : Exception(message);
}