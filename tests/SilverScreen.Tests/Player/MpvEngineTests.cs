using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class MpvEngineTests
{
    [Fact]
    public void Load_KeepsShowingLoadingUntilFileLoadedAndPlaybackRestart()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        using var engine = new MpvEngine(native, static action => action());
        var states = new ConcurrentQueue<MpvState>();
        engine.StateChanged += (_, state) => states.Enqueue(state);

        engine.Load(new MpvMediaSource("https://cdn.example.com/video.webm"));

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/video.webm|replace") &&
                  native.EntryId == 1,
            TimeSpan.FromSeconds(2)));

        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));
        native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));
        Assert.True(SpinWait.SpinUntil(
            () => states.Any(s => s is { HasMedia: true, IsLoading: true }),
            TimeSpan.FromSeconds(2)));
        Assert.DoesNotContain(states, s => s is { HasMedia: true, IsLoading: false });

        native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PlaybackRestart, 0, 0, 0));
        Assert.True(SpinWait.SpinUntil(
            () => states.Any(s => s is { HasMedia: true, IsLoading: false }),
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Load_RejectedCommand_ClearsLoadingAndRaisesEngineError()
    {
        var native = new RecordingNative { RejectedCommand = "loadfile" };
        using var engine = new MpvEngine(native, static action => action());
        var states = new ConcurrentQueue<MpvState>();
        var errors = new ConcurrentQueue<string>();
        engine.StateChanged += (_, s) => states.Enqueue(s);
        engine.EngineError += (_, msg) => errors.Enqueue(msg);

        engine.Load(new MpvMediaSource("https://cdn.example.com/video.webm"));

        Assert.True(SpinWait.SpinUntil(() => errors.TryPeek(out _), TimeSpan.FromSeconds(2)));
        Assert.Single(errors);
        Assert.Contains("error -1", errors.Single());
        Assert.Contains(states, s => s is { IsLoading: false, HasMedia: false });
    }

    [Fact]
    public void LateEventsFromPreviousEntry_CannotCorruptReplacementLoad()
    {
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action());
        var states = new ConcurrentQueue<MpvState>();
        var ended = new ConcurrentQueue<MpvMediaEndedEventArgs>();
        engine.StateChanged += (_, s) => states.Enqueue(s);
        engine.MediaEnded += (_, args) => ended.Enqueue(args);

        engine.Load(new MpvMediaSource("https://cdn.example.com/first.webm"));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));

        engine.Load(new MpvMediaSource(
            "https://cdn.example.com/second.webm",
            ExternalSubtitles: [new MpvExternalSubtitle("https://cdn.example.com/en.vtt", "en", "English", true)]));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 2, TimeSpan.FromSeconds(2)));

        // Stale events from entry 1 are ignored
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.PlaybackRestart, 0, 0, 0));
        SendEvent(engine, LibMpvEventId.EndFile, new LibMpvEventEndFile(LibMpvEndFileReason.Eof, 0, 1, 0, 0));
        SendEvent(engine, LibMpvEventId.EndFile, new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, 1, 0, 0));
        Assert.DoesNotContain(states, s => s.HasMedia);
        Assert.Empty(ended);

        // Events for entry 2 take effect
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(2));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.PlaybackRestart, 0, 0, 0));

        Assert.Contains(states, s => s is { HasMedia: true, IsLoading: false });
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("async|sub-add|https://cdn.example.com/en.vtt|select|English|en"),
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Load_AdaptiveSource_AppliesAudioUserAgentAndPostLoadRestore()
    {
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action());

        engine.Load(new MpvMediaSource(
            "https://cdn.example.com/video.webm",
            "https://cdn.example.com/audio.webm",
            "TestUA/1.0",
            KeepOpen: false,
            StartPosition: TimeSpan.FromSeconds(42),
            StartPaused: true,
            RestoreVolume: 65,
            RestoreSpeed: 1.5,
            ExternalSubtitles:
            [
                new MpvExternalSubtitle("https://cdn.example.com/fr.vtt", "fr", "French", false),
                new MpvExternalSubtitle("https://cdn.example.com/en.vtt", "en", "English", true)
            ]));

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/video.webm|replace"),
            TimeSpan.FromSeconds(2)));

        Assert.Contains(("user-agent", "TestUA/1.0"), native.StringProperties);
        Assert.Contains(("keep-open", "no"), native.StringProperties);
        Assert.Contains(("sid", "no"), native.StringProperties);
        Assert.Contains(("pause", false), native.FlagProperties);
        Assert.Equal(
            [
                "change-list|audio-files|clr|",
                "change-list|audio-files|append|https://cdn.example.com/audio.webm",
                "loadfile|https://cdn.example.com/video.webm|replace"
            ],
            native.Commands.ToArray());

        engine.HandleFileLoaded();

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("seek|42|absolute+exact") &&
                  native.FlagProperties.Contains(("pause", true)),
            TimeSpan.FromSeconds(2)));
        // Selected subtitle is loaded immediately; unselected subtitles are deferred until chosen.
        Assert.DoesNotContain("async|sub-add|https://cdn.example.com/fr.vtt|auto|French|fr", native.Commands);
        Assert.Contains("async|sub-add|https://cdn.example.com/en.vtt|select|English|en", native.Commands);
        Assert.Contains(("volume", 65.0), native.DoubleProperties);
        Assert.Contains(("speed", 1.5), native.DoubleProperties);

        // Deferred unselected subtitles remain visible in track state and load lazily on selection
        var deferredFrench = Assert.Single(engine.State.SubtitleTracks, t => t.Language == "fr");
        Assert.True(deferredFrench.Id < 0);
        Assert.False(deferredFrench.IsSelected);

        engine.SelectSubtitleTrack(deferredFrench.Id);
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("async|sub-add|https://cdn.example.com/fr.vtt|select|French|fr"),
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Load_UsesPreparedSubtitlePath_AndDeletesTempFileOnStop()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"silverscreen-test-sub-{Guid.NewGuid():N}.ass");
        File.WriteAllText(tempFile, "[Script Info]\n");

        var preparer = new FakeSubtitlePreparer((_, _, _) =>
            Task.FromResult(new PreparedExternalSubtitle(tempFile, tempFile)));
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action(), preparer);

        engine.Load(new MpvMediaSource(
            "https://cdn.example.com/video.webm",
            UserAgent: "TestUA/2.0",
            ExternalSubtitles:
            [
                new MpvExternalSubtitle("https://www.youtube.com/api/timedtext?v=abc&lang=en&fmt=vtt", "en", "English",
                    true)
            ]));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));
        engine.HandleFileLoaded();

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains($"async|sub-add|{tempFile}|select|English|en"),
            TimeSpan.FromSeconds(2)));
        Assert.True(File.Exists(tempFile));

        engine.Stop();

        Assert.False(File.Exists(tempFile));
    }

    [Fact]
    public void SetSubtitlePosition_UpdatesSubPosPropertyAndClampsRange()
    {
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action());

        engine.SetSubtitlePosition(86.5);
        Assert.True(SpinWait.SpinUntil(
            () => native.DoubleProperties.Contains(("sub-pos", 86.5)),
            TimeSpan.FromSeconds(2)));

        engine.SetSubtitlePosition(-10.0);
        Assert.True(SpinWait.SpinUntil(
            () => native.DoubleProperties.Contains(("sub-pos", 0.0)),
            TimeSpan.FromSeconds(2)));

        engine.SetSubtitlePosition(200.0);
        Assert.True(SpinWait.SpinUntil(
            () => native.DoubleProperties.Contains(("sub-pos", 150.0)),
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void EndFileError_PreservesHttp403StatusAcrossLaterGenericLogs()
    {
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action());
        var ended = new ConcurrentQueue<MpvMediaEndedEventArgs>();
        engine.MediaEnded += (_, args) => ended.Enqueue(args);

        engine.Load(new MpvMediaSource("https://cdn.example.com/video.webm"));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));

        SendLogMessage(engine, "ffmpeg", LibMpvLogLevel.Error, "HTTP error 403 Forbidden");
        SendLogMessage(engine, "stream", LibMpvLogLevel.Error, "Failed to open stream");
        SendEvent(engine, LibMpvEventId.EndFile, new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, 1, 0, 0));

        Assert.True(SpinWait.SpinUntil(() => ended.TryPeek(out _), TimeSpan.FromSeconds(2)));
        var args = ended.Single();
        Assert.Equal(MpvEndReason.Error, args.Reason);
        Assert.Equal(403, args.HttpStatusCode);
    }

    [Fact]
    public void EndFileRedirect_TracksRedirectedEntryId()
    {
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action());
        var ended = new ConcurrentQueue<MpvMediaEndedEventArgs>();
        engine.MediaEnded += (_, args) => ended.Enqueue(args);

        engine.Load(new MpvMediaSource("https://cdn.example.com/redirect.m3u8"));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));

        SendEvent(engine, LibMpvEventId.EndFile, new LibMpvEventEndFile(LibMpvEndFileReason.Redirect, 0, 1, 42, 1));
        Assert.Empty(ended);

        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(42));
        SendEvent(engine, LibMpvEventId.EndFile, new LibMpvEventEndFile(LibMpvEndFileReason.Eof, 0, 42, 0, 0));
        Assert.Single(ended);
        Assert.Equal(MpvEndReason.Eof, ended.Single().Reason);
    }

    [Theory]
    [InlineData("Waiting 4.5 seconds for the stream to become available", true, 4.5)]
    [InlineData("Waiting 12,5 seconds for the stream to become available", true, 12.5)]
    [InlineData("Normal info message", false, 0)]
    public void TryParseStreamDelay_ParsesExpectedDelay(string text, bool expected, double seconds)
    {
        var matched = MpvEngine.TryParseStreamDelay(text, out var delay);
        Assert.Equal(expected, matched);
        if (expected) Assert.Equal(TimeSpan.FromSeconds(seconds), delay);
    }

    [Fact]
    public void GetPlaybackStats_ReadsPropertiesAndTracks()
    {
        var native = new RecordingNative();
        native.ReadableProperties["media-title"] = "Sample Video";
        native.ReadableProperties["video-codec"] = "vp9";
        native.ReadableProperties["video-params/w"] = "1920";
        native.ReadableProperties["video-params/h"] = "1080";
        native.ReadableProperties["audio-codec-name"] = "opus";
        native.ReadableProperties["mpv-version"] = "mpv 0.39.0";
        native.ReadableProperties["track-list"] = """
                                                  [
                                                    {"id": 1, "type": "video", "codec": "vp9", "demux-w": 1920, "demux-h": 1080, "selected": true},
                                                    {"id": 2, "type": "sub", "lang": "en", "title": "English", "selected": true}
                                                  ]
                                                  """;

        using var engine = new MpvEngine(native, static action => action());
        engine.Load(new MpvMediaSource("https://cdn.example.com/video.webm"));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));

        var stats = engine.GetPlaybackStats(true);
        Assert.NotNull(stats);
        Assert.Equal("Sample Video", stats.Title);
        Assert.Equal("vp9", stats.VideoCodec);
        Assert.Equal(1920, stats.VideoWidth);
        Assert.Equal(1080, stats.VideoHeight);
        Assert.Equal("opus", stats.AudioCodec);
        Assert.Equal("mpv 0.39.0", stats.MpvVersion);
        Assert.Equal(2, stats.Tracks.Count);
        Assert.Equal("English (en)", stats.SubtitleTrack);
    }

    [Fact]
    public void ShutdownAndInitializeRenderer_ReloadsActiveMediaAtSavedPosition()
    {
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action());

        engine.InitializeRenderer();
        engine.Load(new MpvMediaSource("https://cdn.example.com/video.webm"));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));
        SendDoubleProperty(engine, "time-pos", 55.0);

        engine.ShutdownRenderer();
        engine.InitializeRenderer();

        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 2, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(2));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("seek|55|absolute+exact"),
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void GetNextFrameDelayMicroseconds_ReturnsDelayForTimedPresentFrame_AndNullForRedrawOrIdle()
    {
        var native = new RecordingNative
        {
            TimeUs = 10_000_000,
            TimeNs = 10_000_000_000,
            NextFrameInfo = new LibMpvRenderFrameInfo(LibMpvRenderFrameInfoFlags.Present, 10_032_500_000)
        };
        using var engine = new MpvEngine(native, static action => action());

        engine.InitializeRenderer();
        // Before media is loaded (HasMedia == false), should render immediately (null).
        Assert.Null(engine.GetNextFrameDelayMicroseconds());

        engine.Load(new MpvMediaSource("https://cdn.example.com/video.webm"));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));

        // Timed frame in libmpv 2.x nanoseconds -> 32,500 us delay.
        Assert.Equal(32_500, engine.GetNextFrameDelayMicroseconds());

        // Redraw frame -> immediate (null).
        native.NextFrameInfo = new LibMpvRenderFrameInfo(
            LibMpvRenderFrameInfoFlags.Present | LibMpvRenderFrameInfoFlags.Redraw,
            10_032_500_000);
        Assert.Null(engine.GetNextFrameDelayMicroseconds());

        // No frame present -> immediate (null).
        native.NextFrameInfo = new LibMpvRenderFrameInfo(LibMpvRenderFrameInfoFlags.None, 0);
        Assert.Null(engine.GetNextFrameDelayMicroseconds());

        // Target time 0 -> immediate (null).
        native.NextFrameInfo = new LibMpvRenderFrameInfo(LibMpvRenderFrameInfoFlags.Present, 0);
        Assert.Null(engine.GetNextFrameDelayMicroseconds());
    }

    [Theory]
    [InlineData(10_033_000_000L, 10_000_000L, 10_000_000_000L, 33_000L)] // libmpv 2.x nanoseconds
    [InlineData(10_033_000L, 10_000_000L, null, 33_000L)] // libmpv 1.x microseconds (no get_time_ns)
    [InlineData(10_033_000L, 10_000_000L, 10_000_000_000L, 33_000L)] // target_time in us while get_time_ns exists
    [InlineData(9_995_000_000L, 10_000_000L, 10_000_000_000L, null)] // overdue frame -> immediate
    [InlineData(0L, 10_000_000L, 10_000_000_000L, null)] // zero target -> immediate
    [InlineData(10_400_000_000L, 10_000_000L, 10_000_000_000L, 250_000L)] // clamped to 250ms max
    [InlineData(99_000_000_000L, 10_000_000L, 10_000_000_000L, null)] // out-of-range -> immediate
    public void ComputeTargetDelayMicroseconds_HandlesClockUnitsAndBounds(
        long targetTime,
        long nowUs,
        long? nowNs,
        long? expectedDelayUs)
    {
        Assert.Equal(expectedDelayUs, MpvEngine.ComputeTargetDelayMicroseconds(targetTime, nowUs, nowNs));
    }

    [Fact]
    public void DemuxerCacheTime_UpdatesBufferedUntilAndTracksNetworkStreamFlag()
    {
        var native = new RecordingNative();
        using var engine = new MpvEngine(native, static action => action());

        engine.Load(new MpvMediaSource("https://cdn.example.com/video.webm"));
        Assert.True(engine.State.IsNetworkStream);
        Assert.Equal(TimeSpan.Zero, engine.State.BufferedUntil);

        SendDoubleProperty(engine, "demuxer-cache-time", 42.5);
        Assert.Equal(TimeSpan.FromSeconds(42.5), engine.State.BufferedUntil);

        SendNoneProperty(engine, "demuxer-cache-time");
        Assert.Equal(TimeSpan.Zero, engine.State.BufferedUntil);

        engine.Load(new MpvMediaSource("/tmp/local-video.mkv"));
        Assert.False(engine.State.IsNetworkStream);
        Assert.Equal(TimeSpan.Zero, engine.State.BufferedUntil);
    }

    [Fact]
    public void ExternalAudioTracks_LoadsDeferredTrackViaAudioAddAndSwitchesBackViaAid()
    {
        var native = new RecordingNative();
        native.ReadableProperties["aid"] = "1";
        native.ReadableProperties["track-list"] = """
                                                  [
                                                    { "id": 1, "type": "audio", "selected": true, "default": true }
                                                  ]
                                                  """;
        using var engine = new MpvEngine(native, static action => action());

        var externalAudio = new MpvExternalAudioTrack[]
        {
            new("https://cdn.example.com/en.webm", "en.3", "en", "English", false, false, true),
            new("https://cdn.example.com/ja.webm", "ja.4", "ja", "Japanese original", true, true)
        };

        engine.Load(new MpvMediaSource(
            "https://cdn.example.com/video.webm",
            "https://cdn.example.com/ja.webm",
            ExternalAudioTracks: externalAudio));
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(engine, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));
        engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));

        Assert.Equal(2, engine.State.AudioTracks.Count);
        Assert.Equal("English", engine.State.AudioTracks[0].Label);
        Assert.True(engine.State.AudioTracks[0].IsAutoDubbed);
        Assert.False(engine.State.AudioTracks[0].IsSelected);
        Assert.True(engine.State.AudioTracks[0].Id < 0);

        Assert.Equal("Japanese original", engine.State.AudioTracks[1].Label);
        Assert.False(engine.State.AudioTracks[1].IsAutoDubbed);
        Assert.True(engine.State.AudioTracks[1].IsSelected);
        Assert.Equal(1, engine.State.AudioTracks[1].Id);

        // Select the deferred English auto-dub track -> issues async audio-add
        engine.SelectAudioTrack(engine.State.AudioTracks[0].Id);
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("async|audio-add|https://cdn.example.com/en.webm|select|English|en"),
            TimeSpan.FromSeconds(2)));

        // Simulate mpv adding track id 2 and selecting it
        native.ReadableProperties["aid"] = "2";
        native.ReadableProperties["track-list"] = """
                                                  [
                                                    { "id": 1, "type": "audio", "selected": false, "default": true },
                                                    { "id": 2, "type": "audio", "title": "English", "lang": "en", "selected": true, "default": false }
                                                  ]
                                                  """;
        SendInt64Property(engine, "track-list/count", 2);

        // Order is preserved, metadata is preserved, English is now native id 2 and selected
        Assert.Equal(2, engine.State.AudioTracks.Count);
        Assert.Equal("English", engine.State.AudioTracks[0].Label);
        Assert.Equal(2, engine.State.AudioTracks[0].Id);
        Assert.True(engine.State.AudioTracks[0].IsAutoDubbed);
        Assert.True(engine.State.AudioTracks[0].IsSelected);

        Assert.Equal("Japanese original", engine.State.AudioTracks[1].Label);
        Assert.Equal(1, engine.State.AudioTracks[1].Id);
        Assert.False(engine.State.AudioTracks[1].IsSelected);

        // Switch back to Japanese original -> uses aid=1 directly without re-adding
        engine.SelectAudioTrack(1);
        Assert.True(SpinWait.SpinUntil(
            () => native.StringProperties.Contains(("aid", "1")),
            TimeSpan.FromSeconds(2)));
    }

    private static void SendInt64Property(MpvEngine engine, string name, long value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        var namePtr = Marshal.AllocCoTaskMem(nameBytes.Length);
        var valPtr = Marshal.AllocCoTaskMem(sizeof(long));
        var propPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        try
        {
            Marshal.Copy(nameBytes, 0, namePtr, nameBytes.Length);
            Marshal.StructureToPtr(value, valPtr, false);
            Marshal.StructureToPtr(new LibMpvEventProperty(namePtr, LibMpvFormat.Int64, valPtr), propPtr, false);
            engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, propPtr));
        }
        finally
        {
            Marshal.FreeCoTaskMem(propPtr);
            Marshal.FreeCoTaskMem(valPtr);
            Marshal.FreeCoTaskMem(namePtr);
        }
    }

    private static void SendNoneProperty(MpvEngine engine, string name)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        var namePtr = Marshal.AllocCoTaskMem(nameBytes.Length);
        var propPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        try
        {
            Marshal.Copy(nameBytes, 0, namePtr, nameBytes.Length);
            Marshal.StructureToPtr(new LibMpvEventProperty(namePtr, LibMpvFormat.None, 0), propPtr, false);
            engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, propPtr));
        }
        finally
        {
            Marshal.FreeCoTaskMem(propPtr);
            Marshal.FreeCoTaskMem(namePtr);
        }
    }

    private static void SendEvent<T>(MpvEngine engine, LibMpvEventId eventId, T data) where T : struct
    {
        var pointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<T>());
        try
        {
            Marshal.StructureToPtr(data, pointer, false);
            engine.HandleEvent(new LibMpvEvent((int)eventId, 0, 0, pointer));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static void SendDoubleProperty(MpvEngine engine, string name, double value)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        var namePtr = Marshal.AllocCoTaskMem(nameBytes.Length);
        var valPtr = Marshal.AllocCoTaskMem(sizeof(double));
        var propPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        try
        {
            Marshal.Copy(nameBytes, 0, namePtr, nameBytes.Length);
            Marshal.StructureToPtr(value, valPtr, false);
            Marshal.StructureToPtr(new LibMpvEventProperty(namePtr, LibMpvFormat.Double, valPtr), propPtr, false);
            engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, propPtr));
        }
        finally
        {
            Marshal.FreeCoTaskMem(propPtr);
            Marshal.FreeCoTaskMem(valPtr);
            Marshal.FreeCoTaskMem(namePtr);
        }
    }

    private static void SendLogMessage(MpvEngine engine, string prefix, LibMpvLogLevel level, string text)
    {
        var prefixBytes = Encoding.UTF8.GetBytes(prefix + '\0');
        var textBytes = Encoding.UTF8.GetBytes(text + '\0');
        var prefixPtr = Marshal.AllocCoTaskMem(prefixBytes.Length);
        var textPtr = Marshal.AllocCoTaskMem(textBytes.Length);
        var msgPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventLogMessage>());
        try
        {
            Marshal.Copy(prefixBytes, 0, prefixPtr, prefixBytes.Length);
            Marshal.Copy(textBytes, 0, textPtr, textBytes.Length);
            Marshal.StructureToPtr(new LibMpvEventLogMessage(prefixPtr, 0, textPtr, level), msgPtr, false);
            engine.HandleEvent(new LibMpvEvent((int)LibMpvEventId.LogMessage, 0, 0, msgPtr));
        }
        finally
        {
            Marshal.FreeCoTaskMem(msgPtr);
            Marshal.FreeCoTaskMem(textPtr);
            Marshal.FreeCoTaskMem(prefixPtr);
        }
    }

    private sealed class FakeSubtitlePreparer(
        Func<MpvExternalSubtitle, string?, CancellationToken, Task<PreparedExternalSubtitle>> prepare)
        : IExternalSubtitlePreparer
    {
        public Task<PreparedExternalSubtitle> PrepareAsync(
            MpvExternalSubtitle subtitle,
            string? userAgent = null,
            CancellationToken cancellationToken = default)
        {
            return prepare(subtitle, userAgent, cancellationToken);
        }
    }

    private sealed class RecordingNative : ILibMpvNativeApi
    {
        private readonly AutoResetEvent _eventSignal = new(false);
        private bool _shutdown;
        public bool KeepEventLoopAlive { get; init; }
        public string? RejectedCommand { get; init; }
        public long EntryId { get; private set; }
        public ConcurrentQueue<string> Commands { get; } = new();
        public ConcurrentQueue<(string Name, string Value)> StringProperties { get; } = new();
        public ConcurrentQueue<(string Name, bool Value)> FlagProperties { get; } = new();
        public ConcurrentQueue<(string Name, double Value)> DoubleProperties { get; } = new();
        public ConcurrentQueue<LibMpvEvent> EventsToYield { get; } = new();
        public Dictionary<string, string> ReadableProperties { get; } = new(StringComparer.Ordinal);

        public LibMpvRenderFrameInfo? NextFrameInfo { get; set; }
        public long TimeUs { get; init; }
        public long? TimeNs { get; init; }

        public bool IsAvailable => true;
        public string? AvailabilityError => null;

        public nint Create()
        {
            return 1;
        }

        public int Initialize(nint handle)
        {
            return 0;
        }

        public void Destroy(nint handle)
        {
        }

        public int SetOptionString(nint handle, string name, string value)
        {
            return 0;
        }

        public int SetPropertyString(nint handle, string name, string value)
        {
            StringProperties.Enqueue((name, value));
            return 0;
        }

        public int SetPropertyFlag(nint handle, string name, bool value)
        {
            FlagProperties.Enqueue((name, value));
            return 0;
        }

        public int SetPropertyDouble(nint handle, string name, double value)
        {
            DoubleProperties.Enqueue((name, value));
            return 0;
        }

        public string? GetPropertyString(nint handle, string name)
        {
            return name == "playlist/0/id"
                ? EntryId.ToString(CultureInfo.InvariantCulture)
                : ReadableProperties.GetValueOrDefault(name);
        }

        public int ObserveProperty(nint handle, ulong replyUserdata, string name, LibMpvFormat format)
        {
            return 0;
        }

        public int RequestLogMessages(nint handle, string minLevel)
        {
            return 0;
        }

        public int Command(nint handle, params string[] args)
        {
            var joined = string.Join('|', args);
            if (args.Length > 0 && string.Equals(args[0], RejectedCommand, StringComparison.Ordinal))
                return -1;

            Commands.Enqueue(joined);
            if (args.Length > 0 && args[0] == "loadfile")
                EntryId++;
            return 0;
        }

        public LibMpvEvent WaitEvent(nint handle, double timeoutSeconds)
        {
            if (EventsToYield.TryDequeue(out var ev))
                return ev;

            if (_shutdown || !KeepEventLoopAlive)
                return new LibMpvEvent((int)LibMpvEventId.Shutdown, 0, 0, 0);

            _eventSignal.WaitOne(15);
            return EventsToYield.TryDequeue(out ev)
                ? ev
                : new LibMpvEvent((int)LibMpvEventId.None, 0, 0, 0);
        }

        public void Wakeup(nint handle)
        {
            _shutdown = true;
            _eventSignal.Set();
        }

        public string ErrorString(int error)
        {
            return $"error {error}";
        }

        public int CreateRenderContext(out nint renderContext, nint mpvHandle)
        {
            renderContext = 99;
            return 0;
        }

        public void SetRenderUpdateCallback(nint renderContext, nint callback, nint context)
        {
        }

        public bool TryGetNextFrameInfo(nint context, out LibMpvRenderFrameInfo info)
        {
            if (NextFrameInfo.HasValue)
            {
                info = NextFrameInfo.Value;
                return true;
            }

            info = default;
            return false;
        }

        public long GetTimeUs(nint handle)
        {
            return TimeUs;
        }

        public bool TryGetTimeNs(nint handle, out long timeNs)
        {
            if (TimeNs.HasValue)
            {
                timeNs = TimeNs.Value;
                return true;
            }

            timeNs = 0;
            return false;
        }

        public int Render(nint renderContext, int framebuffer, int width, int height)
        {
            return 0;
        }

        public void FreeRenderContext(nint renderContext)
        {
        }

        public int GetFramebufferBinding()
        {
            return 0;
        }

        public void ClearFramebuffer()
        {
        }

        public void Dispose()
        {
            _eventSignal.Dispose();
        }
    }
}