using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class LibMpvPlayerTests
{
    [Theory]
    [InlineData("HTTP error 403 Forbidden", true)]
    [InlineData("HTTP error 404 Not Found", true)]
    [InlineData("HTTP error 410 Gone", true)]
    [InlineData("HTTP 403 Forbidden", true)]
    [InlineData("HTTP error 503 Service Unavailable (stream expired)", false)]
    [InlineData("HTTP error 500: upstream returned 403", false)]
    [InlineData("Decoder mentioned HTTP 403 in unrelated text", false)]
    [InlineData("stream expired", false)]
    public void IsRecoverableStreamError_RequiresExpiredHttpStatus(string detail, bool expected)
    {
        Assert.Equal(expected, LibMpvPlayer.IsRecoverableStreamError(detail, null));
    }


    [Fact]
    public void LoadKeepsShowingLoadingUntilMpvStartsPlayback()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        player.StateChanged += (_, state) => states.Enqueue(state);

        player.Load(new PlaybackRequest([Video("abc123_X-yZ")]), new AppPreferences());

        Assert.True(SpinWait.SpinUntil(
            () => states.Any(state => state is { IsLoading: true, IsPaused: false }), TimeSpan.FromSeconds(2)));

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Any(command => command.StartsWith("loadfile|", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(2)));
        native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));
        Assert.True(SpinWait.SpinUntil(
            () => states.Any(state => state is { HasMedia: true, IsLoading: true }), TimeSpan.FromSeconds(2)));
        Assert.DoesNotContain(states, state => state is { HasMedia: true, IsLoading: false });

        native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PlaybackRestart, 0, 0, 0));
        Assert.True(SpinWait.SpinUntil(
            () => states.Any(state => state is { HasMedia: true, IsLoading: false }), TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void LoadfileRejectionClearsLoadingAndRaisesPlaybackFailure()
    {
        var native = new RecordingNative { RejectedCommand = "loadfile" };
        using var player = new LibMpvPlayer(native, action => action(), new FakeMediaResolver());
        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        var failures = new ConcurrentQueue<string>();
        player.StateChanged += (_, state) => states.Enqueue(state);
        player.PlaybackFailed += (_, message) => failures.Enqueue(message);

        player.Load(new PlaybackRequest([Video("abc123_X-yZ")]), new AppPreferences());

        Assert.True(SpinWait.SpinUntil(() => failures.TryPeek(out _), TimeSpan.FromSeconds(2)));
        Assert.Single(failures);
        Assert.Contains("error -1", failures.Single());
        Assert.Contains(states, state => !state.IsLoading && !state.HasMedia);
        Assert.DoesNotContain(states, state => state is { IsLoading: true, HasMedia: true });
    }

    [Fact]
    public void RejectedLoadfileCannotFailReplacementGeneration()
    {
        var native = new RecordingNative { RejectedCommand = "loadfile" };
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid2_123456", new ResolvedMedia(
            "https://cdn.example.com/replacement.webm", null, "Best", null, null));
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        var failures = new ConcurrentQueue<string>();
        player.StateChanged += (_, state) => states.Enqueue(state);
        player.PlaybackFailed += (_, message) => failures.Enqueue(message);
        native.OnRejectedCommand = () =>
        {
            native.RejectedCommand = null;
            player.Load(new PlaybackRequest([Video("vid2_123456")]), new AppPreferences());
        };

        player.Load(new PlaybackRequest([Video("abc123_X-yZ")]), new AppPreferences());

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/replacement.webm|replace"),
            TimeSpan.FromSeconds(5)));
        Assert.Empty(failures);
        Assert.Contains(states, state => state is { PlaylistIndex: 0, IsLoading: true });
    }


    [Fact]
    public void LateMpvEventsCannotMarkOrAdvanceAReplacementItem()
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        const string subtitle = "https://cdn.example.com/second.vtt";
        resolver.SetMedia("vid2_123456", new ResolvedMedia("https://cdn.example.com/second.webm",
            null, "Best", null, null, Subtitles: [new ResolvedSubtitleTrack(subtitle, "en", "English")]));
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        var failures = new ConcurrentQueue<string>();
        player.StateChanged += (_, state) => states.Enqueue(state);
        player.PlaybackFailed += (_, message) => failures.Enqueue(message);

        player.Load(new PlaybackRequest([Video("vid1_123456"), Video("vid2_123456"), Video("vid3_123456")]),
            new AppPreferences { AutoAdvanceNextVideo = true });
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 1, TimeSpan.FromSeconds(2)));
        SendEvent(player, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));

        player.PlayPlaylistIndex(1);
        Assert.True(SpinWait.SpinUntil(() => native.EntryId == 2, TimeSpan.FromSeconds(2)));
        player.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));
        player.HandleEvent(new LibMpvEvent((int)LibMpvEventId.PlaybackRestart, 0, 0, 0));
        SendEvent(player, LibMpvEventId.EndFile, new LibMpvEventEndFile(LibMpvEndFileReason.Eof, 0, 1, 0, 0));
        SendEvent(player, LibMpvEventId.EndFile, new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, 1, 0, 0));
        Assert.Contains(states, state => state is { PlaylistIndex: 1, HasMedia: false, IsLoading: true });
        Assert.DoesNotContain(states, state => state.HasMedia || state.PlaylistIndex == 2);
        Assert.Empty(failures);

        SendEvent(player, LibMpvEventId.StartFile, new LibMpvEventStartFile(2));
        player.HandleEvent(new LibMpvEvent((int)LibMpvEventId.FileLoaded, 0, 0, 0));
        player.HandleEvent(new LibMpvEvent((int)LibMpvEventId.PlaybackRestart, 0, 0, 0));
        Assert.Contains(states, state => state is { PlaylistIndex: 1, HasMedia: true, IsLoading: false });
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Any(command =>
                command.StartsWith($"async|sub-add|{subtitle}|", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(2)));
    }

    private static void SendEvent<T>(LibMpvPlayer player, LibMpvEventId eventId, T data) where T : struct
    {
        var pointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<T>());
        try
        {
            Marshal.StructureToPtr(data, pointer, false);
            player.HandleEvent(new LibMpvEvent((int)eventId, 0, 0, pointer));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    [Fact]
    public void LoadResetsMpvPauseStateBeforeReplacingVideo()
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        using var player = new LibMpvPlayer(native, action => action(), resolver);

        player.Load(new PlaybackRequest([Video("abc123_X-yZ")]), new AppPreferences());

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Any(command => command.StartsWith("loadfile|", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(2)));
        Assert.Contains(("pause", false), native.FlagProperties);
    }

    [Theory]
    [InlineData(true, "select")]
    [InlineData(false, "auto")]
    public void Load_DirectAdaptiveStream_OpensAudioWithVideoAndAddsCaptionsAsynchronously(
        bool subtitlesEnabled, string preferredTrackFlag)
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("abc123_X-yZ", new ResolvedMedia(
            "https://cdn.example.com/video-1080p.webm",
            "https://cdn.example.com/audio-opus.webm",
            "1080p",
            DateTimeOffset.UtcNow.AddHours(6),
            null,
            false,
            "SilverScreenTestUA/1.0",
            [
                new ResolvedSubtitleTrack("https://cdn.example.com/sub-fr.vtt", "fr", "French"),
                new ResolvedSubtitleTrack("https://cdn.example.com/sub-en-auto.vtt", "en", "English (auto)", true),
                new ResolvedSubtitleTrack("https://cdn.example.com/sub-en.vtt", "en", "English")
            ]));
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var prefs = new AppPreferences { PreferredSubtitleLanguage = "en", SubtitlesEnabled = subtitlesEnabled };

        player.Load(new PlaybackRequest([Video("abc123_X-yZ")]), prefs);

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/video-1080p.webm|replace"),
            TimeSpan.FromSeconds(2)));

        Assert.Contains(("user-agent", "SilverScreenTestUA/1.0"), native.StringProperties);
        Assert.Equal(
            [
                "change-list|audio-files|clr|",
                "change-list|audio-files|append|https://cdn.example.com/audio-opus.webm",
                "loadfile|https://cdn.example.com/video-1080p.webm|replace"
            ],
            native.Commands.ToArray());
        Assert.Contains(("sid", "no"), native.StringProperties);

        Assert.DoesNotContain(native.StringProperties,
            p => p.Name.StartsWith("ytdl", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(native.StringProperties, p => p.Name == "script-opts");
        Assert.DoesNotContain(native.StringProperties, p => p.Name == "cookies-file");
        Assert.DoesNotContain(native.Commands, c => c.Contains("watch?v=", StringComparison.OrdinalIgnoreCase));

        player.HandleFileLoaded();

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Count(c => c.StartsWith("async|sub-add|", StringComparison.Ordinal)) == 3,
            TimeSpan.FromSeconds(2)));
        Assert.Contains("async|sub-add|https://cdn.example.com/sub-fr.vtt|auto|French|fr", native.Commands);
        Assert.Contains("async|sub-add|https://cdn.example.com/sub-en-auto.vtt|auto|English (auto)|en",
            native.Commands);
        Assert.Contains($"async|sub-add|https://cdn.example.com/sub-en.vtt|{preferredTrackFlag}|English|en",
            native.Commands);
        Assert.DoesNotContain(native.Commands, c => c.StartsWith("audio-add|", StringComparison.Ordinal));

        player.SetPaused(true);
        player.SeekAbsolute(10);
        player.SetPaused(false);
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("seek|10|absolute+exact") && native.FlagProperties.Count == 3,
            TimeSpan.FromSeconds(2)));
        Assert.Equal([("pause", false), ("pause", true), ("pause", false)], native.FlagProperties.ToArray());
    }

    [Fact]
    public void Load_MuxedOrLiveHlsStream_ClearsAudioFilesAndReportsIsLive()
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("live123_XyZ", new ResolvedMedia(
            "https://manifest.example.com/live/master.m3u8",
            null,
            "Best",
            DateTimeOffset.UtcNow.AddHours(2),
            null,
            true));
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        player.StateChanged += (_, state) => states.Enqueue(state);

        player.Load(new PlaybackRequest([Video("live123_XyZ")]), new AppPreferences());

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://manifest.example.com/live/master.m3u8|replace"),
            TimeSpan.FromSeconds(2)));
        Assert.Contains(("ytdl", "no"), native.OptionStrings);
        Assert.Contains(("user-agent", "libmpv"), native.StringProperties);
        Assert.Contains("change-list|audio-files|clr|", native.Commands);
        Assert.DoesNotContain(native.Commands,
            c => c.StartsWith("change-list|audio-files|append|", StringComparison.Ordinal));

        player.HandleFileLoaded();
        Assert.True(SpinWait.SpinUntil(() => states.Any(s => s is { HasMedia: true, IsLive: true }),
            TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(true, "auto")]
    [InlineData(false, "no")]
    public void Load_LocalFile_BypassesResolverAndHonorsSubtitleSetting(bool subtitlesEnabled, string expectedSid)
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var localVideo = new VideoSummary("local-1", "Local Video", "Local", TimeSpan.FromMinutes(2), "", false,
            LocalFilePath: "/tmp/test-video.mkv");

        player.Load(new PlaybackRequest([localVideo]), new AppPreferences { SubtitlesEnabled = subtitlesEnabled });

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|/tmp/test-video.mkv|replace"),
            TimeSpan.FromSeconds(2)));
        Assert.Empty(resolver.ResolveCalls);
        Assert.Contains(("ytdl", "no"), native.OptionStrings);
        Assert.Contains(("user-agent", "libmpv"), native.StringProperties);
        Assert.Contains("change-list|audio-files|clr|", native.Commands);
        Assert.DoesNotContain(native.Commands,
            c => c.StartsWith("change-list|audio-files|append|", StringComparison.Ordinal));
        Assert.Contains(("sid", expectedSid), native.StringProperties);
    }

    [Fact]
    public void TimePosPropertyChangesAreCoalescedWhenDeltaAndIntervalAreSmall()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var allocations = new List<nint>();

        nint TimePosEvent(double seconds)
        {
            var namePointer = Marshal.StringToCoTaskMemUTF8("time-pos");
            var dataPointer = Marshal.AllocCoTaskMem(sizeof(double));
            Marshal.StructureToPtr(seconds, dataPointer, false);
            var property = new LibMpvEventProperty(namePointer, LibMpvFormat.Double, dataPointer);
            var propertyPointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
            Marshal.StructureToPtr(property, propertyPointer, false);
            allocations.AddRange([propertyPointer, dataPointer, namePointer]);
            return propertyPointer;
        }

        try
        {
            using var player = new LibMpvPlayer(native, action => action());
            var states = new ConcurrentQueue<LibMpvPlaybackState>();
            player.StateChanged += (_, state) => states.Enqueue(state);

            // First update emits immediately; tiny rapid increments within 150ms and <0.20s are coalesced;
            // a >= 0.20s jump emits immediately.
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, TimePosEvent(1.00)));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, TimePosEvent(1.03)));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, TimePosEvent(1.06)));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, TimePosEvent(5.00)));

            Assert.True(SpinWait.SpinUntil(() => states.Any(s => s.Position == TimeSpan.FromSeconds(5.00)),
                TimeSpan.FromSeconds(2)));
            Assert.Equal(2, states.Count);
        }
        finally
        {
            foreach (var allocation in allocations)
                Marshal.FreeCoTaskMem(allocation);
        }
    }

    [Fact]
    public void MpvIpcPlaybackProtocol_ParsesPropertyChangeAndRequestResponseWithOutOfOrderKeys()
    {
        var state = PlaybackPresenceState.CreateInitial(DateTimeOffset.UtcNow);

        Assert.True(MpvIpcPlaybackProtocol.TryApply(
            """{"data":42.5,"name":"time-pos","event":"property-change"}""",
            ref state,
            out var prop1));
        Assert.Equal("time-pos", prop1);
        Assert.Equal(TimeSpan.FromSeconds(42.5), state.Position);

        Assert.True(MpvIpcPlaybackProtocol.TryApply(
            """{"error":"success","data":true,"request_id":102}""",
            ref state,
            out var prop2));
        Assert.Equal("pause", prop2);
        Assert.True(state.IsPaused);

        Assert.False(MpvIpcPlaybackProtocol.TryApply("{ malformed", ref state, out _));
    }

    [Fact]
    public void QueueNavigation_MovePlaylistPlayIndexPreloadAndAutoAdvanceOnEof()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1.webm", null, "1080p", DateTimeOffset.UtcNow.AddHours(6), null));
        resolver.SetMedia("vid2_123456", new ResolvedMedia(
            "https://cdn.example.com/vid2.webm", "https://cdn.example.com/aud2.webm", "1080p",
            DateTimeOffset.UtcNow.AddHours(6), null));
        var localVideo = new VideoSummary("local-3", "Local 3", "Local", TimeSpan.FromMinutes(1), "", false,
            LocalFilePath: "/tmp/vid3.mkv");
        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        player.StateChanged += (_, s) => states.Enqueue(s);

        player.Load(new PlaybackRequest([Video("vid1_123456"), Video("vid2_123456"), localVideo]),
            new AppPreferences { AutoAdvanceNextVideo = true });

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1.webm|replace"),
            TimeSpan.FromSeconds(2)));
        Assert.Contains(("keep-open", "no"), native.StringProperties);
        Assert.Contains(resolver.PreloadCalls, ids => ids.SequenceEqual(["vid2_123456"]));

        // Simulate EOF on vid1 -> auto-advances to vid2 (index 1)
        var endFile = new LibMpvEventEndFile(LibMpvEndFileReason.Eof, 0, 1, 0, 0);
        var pEndFile = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventEndFile>());
        Marshal.StructureToPtr(endFile, pEndFile, false);
        try
        {
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.EndFile, 0, 0, pEndFile));
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid2.webm|replace"),
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pEndFile);
        }

        Assert.True(SpinWait.SpinUntil(() => states.Any(s => s.PlaylistIndex == 1), TimeSpan.FromSeconds(2)));

        // Move forward to local video (index 2) -> keep-open becomes "always" on last item
        player.MovePlaylist(true);
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|/tmp/vid3.mkv|replace"),
            TimeSpan.FromSeconds(2)));
        Assert.Equal("always", native.StringProperties.Last(p => p.Name == "keep-open").Value);

        // Move back to index 0
        player.PlayPlaylistIndex(0);
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Count(c => c == "loadfile|https://cdn.example.com/vid1.webm|replace") == 2,
            TimeSpan.FromSeconds(2)));
    }


    [Fact]
    public void SubtitleSelectionUsesMpvSubtitleIdsAndSupportsTurningSubtitlesOff()
    {
        var native = new RecordingNative();
        using var player = new LibMpvPlayer(native, action => action());

        player.SelectSubtitleTrack(42);
        player.SelectSubtitleTrack(0);

        Assert.True(SpinWait.SpinUntil(() => native.StringProperties.Count(property => property.Name == "sid") == 2,
            TimeSpan.FromSeconds(2)));
        Assert.Contains(("sid", "42"), native.StringProperties);
        Assert.Contains(("sid", "no"), native.StringProperties);
    }

    [Fact]
    public void FileLoadedPublishesNamedChaptersFromMpv()
    {
        var native = new RecordingNative();
        native.ReadProperties["chapter-list/count"] = "3";
        native.ReadProperties["chapter-list/0/time"] = "0";
        native.ReadProperties["chapter-list/0/title"] = "Introduction";
        native.ReadProperties["chapter-list/1/time"] = "42.5";
        native.ReadProperties["chapter-list/1/title"] = "The important part";
        native.ReadProperties["chapter-list/2/time"] = "90";
        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        using var player = new LibMpvPlayer(native, action => action());
        player.StateChanged += (_, state) => states.Enqueue(state);
        player.HandleFileLoaded();

        var chapters = Assert.Single(states).Chapters;
        Assert.Collection(chapters,
            chapter =>
            {
                Assert.Equal(TimeSpan.Zero, chapter.Start);
                Assert.Equal("Introduction", chapter.Title);
            },
            chapter =>
            {
                Assert.Equal(TimeSpan.FromSeconds(42.5), chapter.Start);
                Assert.Equal("The important part", chapter.Title);
            },
            chapter =>
            {
                Assert.Equal(TimeSpan.FromSeconds(90), chapter.Start);
                Assert.Equal("Chapter 3", chapter.Title);
            });
    }

    [Fact]
    public void SeekAbsoluteDispatchesExactAndKeyframeCommands()
    {
        var native = new RecordingNative();
        using var player = new LibMpvPlayer(native, action => action());

        player.SeekAbsolute(42.5);
        Assert.True(SpinWait.SpinUntil(() => !native.Commands.IsEmpty, TimeSpan.FromSeconds(2)));
        player.SeekAbsolute(100.25, false);

        Assert.True(SpinWait.SpinUntil(() => native.Commands.Count >= 2, TimeSpan.FromSeconds(2)));
        Assert.Contains("seek|42.5|absolute+exact", native.Commands);
        Assert.Contains("seek|100.25|absolute+keyframes", native.Commands);
    }

    [Fact]
    public void SeekAbsoluteCoalescesRapidSeeks()
    {
        var blockEvent = new ManualResetEventSlim(false);
        var startedEvent = new ManualResetEventSlim(false);
        var native = new RecordingNative
        {
            BlockCommandEvent = blockEvent,
            CommandStartedEvent = startedEvent
        };
        using var player = new LibMpvPlayer(native, action => action());

        player.SeekAbsolute(10, false);
        Assert.True(startedEvent.Wait(TimeSpan.FromSeconds(2)));

        // Rapid seeks while first seek is in progress
        player.SeekAbsolute(20, false);
        player.SeekAbsolute(30, false);
        player.SeekAbsolute(40);

        native.BlockCommandEvent = null;
        blockEvent.Set();

        Assert.True(SpinWait.SpinUntil(() => native.Commands.Count >= 2, TimeSpan.FromSeconds(2)));
        Thread.Sleep(50);

        Assert.Equal(2, native.Commands.Count);
        Assert.Contains("seek|10|absolute+keyframes", native.Commands);
        Assert.Contains("seek|40|absolute+exact", native.Commands);
    }

    [Fact]
    public void ProcessesLogMessageEventWithoutError()
    {
        var native = new RecordingNative();
        var prefix = Marshal.StringToHGlobalAnsi("cplayer");
        var text = Marshal.StringToHGlobalAnsi("custom mpv warning message\n");
        var level = Marshal.StringToHGlobalAnsi("warn");
        var logMsg = new LibMpvEventLogMessage(prefix, level, text, LibMpvLogLevel.Warn);
        var pLogMsg = Marshal.AllocHGlobal(Marshal.SizeOf<LibMpvEventLogMessage>());
        Marshal.StructureToPtr(logMsg, pLogMsg, false);

        try
        {
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.LogMessage, 0, 0, pLogMsg));
            using var player = new LibMpvPlayer(native, action => action());

            Assert.True(SpinWait.SpinUntil(() => native.EventsToYield.IsEmpty, TimeSpan.FromSeconds(2)));
        }
        finally
        {
            Marshal.FreeHGlobal(pLogMsg);
            Marshal.FreeHGlobal(level);
            Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(prefix);
        }
    }


    [Fact]
    public void SeekRelativeDispatchesRelativeExactCommand()
    {
        var native = new RecordingNative();
        using var player = new LibMpvPlayer(native, action => action());

        player.SeekRelative(-10);

        Assert.True(SpinWait.SpinUntil(() => !native.Commands.IsEmpty, TimeSpan.FromSeconds(2)));
        Assert.Contains("seek|-10|relative+exact", native.Commands);
    }

    [Fact]
    public void UpdatePlaylistRequest_WhenCurrentRemoved_SwitchesToNextItem()
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1.webm", null, "1080p", DateTimeOffset.UtcNow.AddHours(6), null));
        resolver.SetMedia("vid2_123456", new ResolvedMedia(
            "https://cdn.example.com/vid2.webm", null, "1080p", DateTimeOffset.UtcNow.AddHours(6), null));
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var video1 = Video("vid1_123456");
        var video2 = Video("vid2_123456");

        player.Load(new PlaybackRequest([video1, video2]), new AppPreferences());
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1.webm|replace"),
            TimeSpan.FromSeconds(2)));

        player.UpdatePlaylistRequest(new PlaybackRequest([video2]));

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/vid2.webm|replace"),
            TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(false, "always")]
    [InlineData(true, "no")]
    public async Task StreamSubmission_UsesUpdatedQueueForKeepOpen(bool addNext, string expectedKeepOpen)
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver
        {
            ResolutionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ResolutionGate = new TaskCompletionSource<YouTubeMediaResolutionResult>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var current = Video("vid1_123456");
        var next = Video("vid2_123456");
        player.Load(new PlaybackRequest(addNext ? [current] : [current, next]),
            new AppPreferences { AutoAdvanceNextVideo = true });
        await resolver.ResolutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        player.UpdatePlaylistRequest(new PlaybackRequest(addNext
            ? [current, next]
            : [current]));
        resolver.ResolutionGate.SetResult(new YouTubeMediaResolutionResult.Success(new ResolvedMedia(
            "https://cdn.example.com/vid1.webm", null, "1080p", DateTimeOffset.UtcNow.AddHours(6), null)));
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1.webm|replace"),
            TimeSpan.FromSeconds(2)));
        Assert.True(SpinWait.SpinUntil(
            () => native.StringProperties.LastOrDefault(p => p.Name == "keep-open").Value == expectedKeepOpen,
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void ShutdownRenderer_CapturesPlaybackPositionAndState_AndRestoresUponReinitialization()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        var pPropName = Marshal.StringToCoTaskMemUTF8("time-pos");
        var pPropData = Marshal.AllocCoTaskMem(sizeof(double));
        Marshal.StructureToPtr(42.5d, pPropData, false);
        var prop = new LibMpvEventProperty(pPropName, LibMpvFormat.Double, pPropData);
        var pProp = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        Marshal.StructureToPtr(prop, pProp, false);

        try
        {
            using var player = new LibMpvPlayer(native, action => action(), resolver);
            var positionUpdated = false;
            player.StateChanged += (_, s) =>
            {
                if (s.Position == TimeSpan.FromSeconds(42.5d)) positionUpdated = true;
            };
            var request = new PlaybackRequest([Video("abc123_X-yZ")]);
            player.Load(request, new AppPreferences());
            player.InitializeRenderer();
            player.HandleFileLoaded();

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, pProp));
            Assert.True(SpinWait.SpinUntil(() => positionUpdated, TimeSpan.FromSeconds(2)));

            // Shutdown renderer (simulates GL unrealize)
            player.ShutdownRenderer();

            // Re-initialize renderer (simulates GL re-realize)
            player.InitializeRenderer();

            // When file is reloaded on resumption, reload snapshot is applied
            player.HandleFileLoaded();

            Assert.True(SpinWait.SpinUntil(() => native.Commands.Any(c => c.Contains("seek|42.5|absolute+exact")),
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pProp);
            Marshal.FreeCoTaskMem(pPropData);
            Marshal.FreeCoTaskMem(pPropName);
        }
    }

    [Fact]
    public void StopAndLoad_RequestRender_AndClearFramebufferUntilMediaLoads()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        using var player = new LibMpvPlayer(native, action => action(), resolver);

        var renderRequests = 0;
        player.RenderRequested += (_, _) => Interlocked.Increment(ref renderRequests);

        player.InitializeRenderer();
        player.Load(new PlaybackRequest([Video("abc123_X-yZ")]), new AppPreferences());
        Assert.True(renderRequests >= 1);

        // While loading (HasMedia == false), Render clears the framebuffer instead of drawing mpv.
        player.Render(1280, 720);
        Assert.Equal(1, native.ClearFramebufferCount);
        Assert.Equal(0, native.RenderCount);

        // Once media is loaded (HasMedia == true), Render delegates to mpv.
        player.HandleFileLoaded();
        player.Render(1280, 720);
        Assert.Equal(1, native.ClearFramebufferCount);
        Assert.Equal(1, native.RenderCount);

        // Exiting while paused (Stop) requests a render and clears the framebuffer on next render.
        var requestsBeforeStop = renderRequests;
        player.SetPaused(true);
        player.Stop();
        Assert.True(renderRequests > requestsBeforeStop);

        player.Render(1280, 720);
        Assert.Equal(2, native.ClearFramebufferCount);
        Assert.Equal(1, native.RenderCount);
    }

    [Fact]
    public void ShutdownRenderer_IgnoresPropertyNotificationsUntilReloadIsConsumed()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        var allocations = new List<nint>();

        nint Property(string name, LibMpvFormat format, Action<nint> write)
        {
            var namePointer = Marshal.StringToCoTaskMemUTF8(name);
            var dataPointer = Marshal.AllocCoTaskMem(format == LibMpvFormat.Double ? sizeof(double) : sizeof(int));
            write(dataPointer);
            var property = new LibMpvEventProperty(namePointer, format, dataPointer);
            var propertyPointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
            Marshal.StructureToPtr(property, propertyPointer, false);
            allocations.AddRange([propertyPointer, dataPointer, namePointer]);
            return propertyPointer;
        }

        var initialPosition = Property("time-pos", LibMpvFormat.Double,
            pointer => Marshal.StructureToPtr(42.5d, pointer, false));
        var initialPause = Property("pause", LibMpvFormat.Flag, pointer => Marshal.WriteInt32(pointer, 1));

        try
        {
            using var player = new LibMpvPlayer(native, action => action(), resolver);
            var initialApplied = false;
            player.StateChanged += (_, s) =>
            {
                if (s.Position == TimeSpan.FromSeconds(42.5d) && s.IsPaused)
                    initialApplied = true;
            };
            player.Load(new PlaybackRequest([Video("abc123_X-yZ")]), new AppPreferences());
            player.InitializeRenderer();
            player.HandleFileLoaded();

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, initialPosition));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, initialPause));
            Assert.True(SpinWait.SpinUntil(() => initialApplied && native.EventsToYield.IsEmpty,
                TimeSpan.FromSeconds(2)));

            player.ShutdownRenderer();

            var changedPosition = Property("time-pos", LibMpvFormat.Double,
                pointer => Marshal.StructureToPtr(99d, pointer, false));
            var changedPause = Property("pause", LibMpvFormat.Flag, pointer => Marshal.WriteInt32(pointer, 0));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, changedPosition));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, changedPause));
            Assert.True(SpinWait.SpinUntil(() => native.EventsToYield.IsEmpty, TimeSpan.FromSeconds(2)));

            player.InitializeRenderer();
            player.HandleFileLoaded();

            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Any(c => c == "seek|42.5|absolute+exact"), TimeSpan.FromSeconds(2)));
            Assert.Contains(native.FlagProperties, p => p.Name == "pause" && p.Value);
        }
        finally
        {
            foreach (var allocation in allocations)
                Marshal.FreeCoTaskMem(allocation);
        }
    }

    [Fact]
    public void ShutdownRenderer_PreservesPauseStateAcrossRendererReinitialization()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        var pPropName = Marshal.StringToCoTaskMemUTF8("pause");
        var pPropData = Marshal.AllocCoTaskMem(sizeof(int));
        Marshal.WriteInt32(pPropData, 1);
        var prop = new LibMpvEventProperty(pPropName, LibMpvFormat.Flag, pPropData);
        var pProp = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        Marshal.StructureToPtr(prop, pProp, false);

        try
        {
            using var player = new LibMpvPlayer(native, action => action(), resolver);
            var request = new PlaybackRequest([Video("abc123_X-yZ")]);
            player.Load(request, new AppPreferences());
            player.InitializeRenderer();
            player.HandleFileLoaded();

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, pProp));
            Assert.True(SpinWait.SpinUntil(() => native.EventsToYield.IsEmpty, TimeSpan.FromSeconds(2)));
            Thread.Sleep(20);

            player.ShutdownRenderer();
            player.InitializeRenderer();
            player.HandleFileLoaded();

            Assert.True(SpinWait.SpinUntil(() => native.FlagProperties.Any(p => p.Name == "pause" && p.Value),
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pProp);
            Marshal.FreeCoTaskMem(pPropData);
            Marshal.FreeCoTaskMem(pPropName);
        }
    }

    [Fact]
    public void GetPlaybackStats_ReturnsPopulatedStatsFromNativeProperties()
    {
        var native = new RecordingNative();
        native.ReadProperties["media-title"] = "Test Title";
        native.ReadProperties["file-format"] = "matroska,webm";
        native.ReadProperties["demuxer"] = "lavf";
        native.ReadProperties["path"] = "https://example.com/video";
        native.ReadProperties["file-size"] = "10485760";
        native.ReadProperties["video-codec"] = "av1";
        native.ReadProperties["video-decoder-name"] = "libdav1d";
        native.ReadProperties["hwdec-current"] = "vaapi";
        native.ReadProperties["video-params/w"] = "1920";
        native.ReadProperties["video-params/h"] = "1080";
        native.ReadProperties["dwidth"] = "1920";
        native.ReadProperties["dheight"] = "1080";
        native.ReadProperties["video-params/aspect"] = "1.777778";
        native.ReadProperties["container-fps"] = "60";
        native.ReadProperties["estimated-vf-fps"] = "59.98";
        native.ReadProperties["video-bitrate"] = "4000000";
        native.ReadProperties["video-params/pixelformat"] = "yuv420p";
        native.ReadProperties["video-params/colormatrix"] = "bt709";
        native.ReadProperties["video-params/colorlevels"] = "limited";
        native.ReadProperties["audio-codec-name"] = "opus";
        native.ReadProperties["audio-params/samplerate"] = "48000";
        native.ReadProperties["audio-params/channels"] = "stereo";
        native.ReadProperties["audio-params/channel-count"] = "2";
        native.ReadProperties["audio-bitrate"] = "160000";
        native.ReadProperties["frame-drop-count"] = "3";
        native.ReadProperties["vo-drop-frame-count"] = "1";
        native.ReadProperties["mistimed-frame-count"] = "0";
        native.ReadProperties["avsync"] = "0.002";
        native.ReadProperties["demuxer-cache-duration"] = "15.5";
        native.ReadProperties["demuxer-cache-state/bytes"] = "5242880";
        native.ReadProperties["percent-pos"] = "42.5";
        native.ReadProperties["mpv-version"] = "mpv 0.38.0";
        native.ReadProperties["ffmpeg-version"] = "7.1";
        native.ReadProperties["track-list/count"] = "1";
        native.ReadProperties["track-list/0/type"] = "video";
        native.ReadProperties["track-list/0/id"] = "1";
        native.ReadProperties["track-list/0/codec"] = "av1";
        native.ReadProperties["track-list/0/demux-w"] = "1920";
        native.ReadProperties["track-list/0/demux-h"] = "1080";
        native.ReadProperties["track-list/0/selected"] = "yes";

        using var player = new LibMpvPlayer(native, action => action());
        player.HandleFileLoaded();

        var stats = player.GetPlaybackStats();
        Assert.NotNull(stats);
        Assert.Equal("Test Title", stats.Title);
        Assert.Equal("matroska,webm", stats.FileFormat);
        Assert.Equal("lavf", stats.Demuxer);
        Assert.Equal(10485760, stats.FileSize);
        Assert.Equal("av1", stats.VideoCodec);
        Assert.Equal("libdav1d", stats.VideoDecoder);
        Assert.Equal("vaapi", stats.HwDec);
        Assert.Equal(1920, stats.VideoWidth);
        Assert.Equal(1080, stats.VideoHeight);
        Assert.Equal(60, stats.ContainerFps);
        Assert.Equal(4000000, stats.VideoBitrate);
        Assert.Equal("opus", stats.AudioCodec);
        Assert.Equal(48000, stats.AudioSampleRate);
        Assert.Equal("stereo", stats.AudioChannelLayout);
        Assert.Equal(160000, stats.AudioBitrate);
        Assert.Equal(3, stats.DroppedFrames);
        Assert.Equal(15.5, stats.CacheDuration);
        Assert.Equal(5242880, stats.CacheBytes);
        Assert.Equal(42.5, stats.PercentPosition);
        Assert.Equal("mpv 0.38.0", stats.MpvVersion);
        Assert.Equal("7.1", stats.FfmpegVersion);
        Assert.Single(stats.Tracks);
        Assert.Equal("av1", stats.Tracks[0].Codec);
        Assert.True(stats.Tracks[0].IsSelected);
    }

    [Fact]
    public void GetPlaybackStats_WithJsonTrackList_ParsesTracksFastAndAccurately()
    {
        var native = new RecordingNative();
        native.ReadProperties["track-list"] = """
                                              [
                                                  {"id": 1, "type": "video", "codec": "av1", "demux-w": 1920, "demux-h": 1080, "demux-fps": 60.0, "selected": true, "default": true},
                                                  {"id": 2, "type": "audio", "codec": "opus", "title": "English", "lang": "eng", "demux-samplerate": 48000, "demux-channels": "stereo", "demux-bitrate": 160000.0, "selected": true, "default": false},
                                                  {"id": 3, "type": "sub", "codec": "webvtt", "title": "French", "lang": "fra", "selected": false, "default": false}
                                              ]
                                              """;

        using var player = new LibMpvPlayer(native, action => action());
        player.HandleFileLoaded();

        var stats = player.GetPlaybackStats();
        Assert.NotNull(stats);
        Assert.Equal(3, stats.Tracks.Count);

        var videoTrack = stats.Tracks[0];
        Assert.Equal(1, videoTrack.Id);
        Assert.Equal("video", videoTrack.Type);
        Assert.Equal("av1", videoTrack.Codec);
        Assert.Equal(1920, videoTrack.Width);
        Assert.Equal(1080, videoTrack.Height);
        Assert.Equal(60.0, videoTrack.Fps);
        Assert.True(videoTrack.IsSelected);
        Assert.True(videoTrack.IsDefault);

        var audioTrack = stats.Tracks[1];
        Assert.Equal(2, audioTrack.Id);
        Assert.Equal("audio", audioTrack.Type);
        Assert.Equal("opus", audioTrack.Codec);
        Assert.Equal("English", audioTrack.Title);
        Assert.Equal("eng", audioTrack.Language);
        Assert.Equal(48000, audioTrack.SampleRate);
        Assert.Equal("stereo", audioTrack.Channels);
        Assert.Equal(160000.0, audioTrack.Bitrate);
        Assert.True(audioTrack.IsSelected);

        var subTrack = stats.Tracks[2];
        Assert.Equal(3, subTrack.Id);
        Assert.Equal("sub", subTrack.Type);
        Assert.Equal("webvtt", subTrack.Codec);
        Assert.Equal("French", subTrack.Title);
        Assert.Equal("fra", subTrack.Language);
        Assert.False(subTrack.IsSelected);
    }

    [Fact]
    public void GetPlaybackStats_WithIncludeTracksFalse_OmitsTracks()
    {
        var native = new RecordingNative();
        native.ReadProperties["track-list"] = """
                                              [
                                                  {"id": 1, "type": "video", "codec": "av1", "demux-w": 1920, "demux-h": 1080, "selected": true}
                                              ]
                                              """;

        using var player = new LibMpvPlayer(native, action => action());
        player.HandleFileLoaded();

        var stats = player.GetPlaybackStats(false);
        Assert.NotNull(stats);
        Assert.Empty(stats.Tracks);
    }

    [Fact]
    public void HandleFileLoaded_WithJsonTrackList_PopulatesSubtitleTracks()
    {
        var native = new RecordingNative();
        native.ReadProperties["sid"] = "2";
        native.ReadProperties["track-list"] = """
                                              [
                                                  {"id": 1, "type": "sub", "title": "English", "lang": "en", "selected": false},
                                                  {"id": 2, "type": "sub", "title": "Japanese", "lang": "ja", "selected": true},
                                                  {"id": 3, "type": "video", "codec": "av1"}
                                              ]
                                              """;

        var states = new ConcurrentQueue<LibMpvPlaybackState>();
        using var player = new LibMpvPlayer(native, action => action());
        player.StateChanged += (_, state) => states.Enqueue(state);
        player.HandleFileLoaded();

        var state = Assert.Single(states);
        Assert.Equal(2, state.SubtitleTracks.Count);
        Assert.Equal(1, state.SubtitleTracks[0].Id);
        Assert.False(state.SubtitleTracks[0].IsSelected);
        Assert.Equal(2, state.SubtitleTracks[1].Id);
        Assert.True(state.SubtitleTracks[1].IsSelected);
    }

    [Fact]
    public void SubtitleTrackAddedAfterFileLoadedAppearsWithoutReloading()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var name = Marshal.StringToCoTaskMemUTF8("track-list/count");
        var count = Marshal.AllocCoTaskMem(sizeof(long));
        var data = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        try
        {
            var states = new ConcurrentQueue<LibMpvPlaybackState>();
            using var player = new LibMpvPlayer(native, action => action());
            player.StateChanged += (_, state) => states.Enqueue(state);
            player.HandleFileLoaded();
            Assert.Empty(Assert.Single(states).SubtitleTracks);

            native.ReadProperties["track-list"] = """
                                                  [{"id": 1, "type": "sub", "title": "English", "lang": "en", "selected": false}]
                                                  """;
            Marshal.WriteInt64(count, 1);
            Marshal.StructureToPtr(new LibMpvEventProperty(name, LibMpvFormat.Int64, count), data, false);
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, data));
            Assert.True(SpinWait.SpinUntil(
                () => states.Any(state => state.SubtitleTracks is [{ Id: 1, IsSelected: false, Language: "en" }]),
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            Marshal.FreeCoTaskMem(data);
            Marshal.FreeCoTaskMem(count);
            Marshal.FreeCoTaskMem(name);
        }
    }

    [Fact]
    public void UpdatePlaylistRequest_SyncsReloadSourceSoRemovedEntryDoesNotReappearOnReload()
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-best.webm", null, "Best", DateTimeOffset.UtcNow.AddHours(6), null));
        using var player = new LibMpvPlayer(native, action => action(), resolver);
        var preferences = new AppPreferences();
        var video1 = Video("vid1_123456");
        var video2 = Video("vid2_123456");
        var video3 = Video("vid3_123456");
        var initialRequest = new PlaybackRequest([video1, video2, video3]);
        player.Load(initialRequest, preferences);
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-best.webm|replace"),
            TimeSpan.FromSeconds(2)));

        player.HandleFileLoaded();

        native.Commands.Clear();

        // Simulate removing vid2 from the queue and updating player's saved request
        var updatedRequest = new PlaybackRequest([video1, video3]);
        player.UpdatePlaylistRequest(updatedRequest);

        // Trigger quality change which reloads the current item without touching removed vid2
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-720p.webm", null, "720p", DateTimeOffset.UtcNow.AddHours(6), null));
        player.SetQuality("720p");

        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-720p.webm|replace"),
            TimeSpan.FromSeconds(2)));
        Assert.DoesNotContain(resolver.PreloadCalls.Last(), id => id == "vid2_123456");
    }

    [Fact]
    public void SetQuality_ResolvesNewQualityAndRestoresPositionAndPauseState()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-1080p.webm", "https://cdn.example.com/aud1.webm", "1080p",
            DateTimeOffset.UtcNow.AddHours(6), null));
        var pPropName = Marshal.StringToCoTaskMemUTF8("time-pos");
        var pPropData = Marshal.AllocCoTaskMem(sizeof(double));
        Marshal.StructureToPtr(42.5d, pPropData, false);
        var prop = new LibMpvEventProperty(pPropName, LibMpvFormat.Double, pPropData);
        var pProp = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        Marshal.StructureToPtr(prop, pProp, false);

        try
        {
            using var player = new LibMpvPlayer(native, action => action(), resolver);
            var positionUpdated = false;
            player.StateChanged += (_, state) =>
            {
                if (state.Position == TimeSpan.FromSeconds(42.5d)) positionUpdated = true;
            };
            player.Load(new PlaybackRequest([Video("vid1_123456")]),
                new AppPreferences { PreferredCodec = PreferredVideoCodec.Vp9 });
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-1080p.webm|replace"),
                TimeSpan.FromSeconds(2)));

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, pProp));
            player.HandleFileLoaded();
            Assert.True(SpinWait.SpinUntil(() => positionUpdated, TimeSpan.FromSeconds(2)));

            resolver.SetMedia("vid1_123456", new ResolvedMedia(
                "https://cdn.example.com/vid1-720p.webm", "https://cdn.example.com/aud1.webm", "720p",
                DateTimeOffset.UtcNow.AddHours(6), null));
            player.SetQuality("720p");

            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-720p.webm|replace"),
                TimeSpan.FromSeconds(2)));
            Assert.Contains(("vid1_123456", "720p", false), resolver.ResolveCalls);

            player.HandleFileLoaded();
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("seek|42.5|absolute+exact"),
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pProp);
            Marshal.FreeCoTaskMem(pPropData);
            Marshal.FreeCoTaskMem(pPropName);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredStream_AfterMediaLoaded_InvalidatesAndRefreshesOnceAndSeeksBack(bool usedFastStartup)
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-stale.webm", "https://cdn.example.com/aud1-stale.webm", "1080p",
            DateTimeOffset.UtcNow.AddHours(6), null) { UsedExperimentalFastStartup = usedFastStartup });

        var pPropName = Marshal.StringToCoTaskMemUTF8("time-pos");
        var pPropData = Marshal.AllocCoTaskMem(sizeof(double));
        Marshal.StructureToPtr(120.0d, pPropData, false);
        var prop = new LibMpvEventProperty(pPropName, LibMpvFormat.Double, pPropData);
        var pProp = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventProperty>());
        Marshal.StructureToPtr(prop, pProp, false);

        var pPrefix = Marshal.StringToCoTaskMemUTF8("ffmpeg");
        var pLevel = Marshal.StringToCoTaskMemUTF8("error");
        var pText = Marshal.StringToCoTaskMemUTF8("HTTP error 403 Forbidden\n");
        var logMsg = new LibMpvEventLogMessage(pPrefix, pLevel, pText, LibMpvLogLevel.Error);
        var pLog = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventLogMessage>());
        Marshal.StructureToPtr(logMsg, pLog, false);

        var endErr = new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, 1, 0, 0);
        var pEndErr = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventEndFile>());
        Marshal.StructureToPtr(endErr, pEndErr, false);

        try
        {
            using var player = new LibMpvPlayer(
                native, action => action(), resolver, TimeSpan.FromMilliseconds(50));
            var failures = new ConcurrentQueue<string>();
            player.PlaybackFailed += (_, msg) => failures.Enqueue(msg);

            player.Load(new PlaybackRequest([Video("vid1_123456")]), new AppPreferences());
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-stale.webm|replace"),
                TimeSpan.FromSeconds(2)));

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.PropertyChange, 0, 0, pProp));
            player.HandleFileLoaded();
            Assert.True(SpinWait.SpinUntil(() => native.EventsToYield.IsEmpty, TimeSpan.FromSeconds(2)));

            // Update resolver with fresh URLs for forceRefresh: true
            resolver.SetMedia("vid1_123456", new ResolvedMedia(
                "https://cdn.example.com/vid1-fresh.webm", "https://cdn.example.com/aud1-fresh.webm", "1080p",
                DateTimeOffset.UtcNow.AddHours(6), null));

            // Simulate HTTP 403 error log + EndFile(Error)
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.LogMessage, 0, 0, pLog));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.EndFile, 0, 0, pEndErr));

            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-fresh.webm|replace"),
                TimeSpan.FromSeconds(2)));
            Assert.Contains("vid1_123456", resolver.InvalidatedIds);
            Assert.Contains(("vid1_123456", "Best", true), resolver.ResolveCalls);
            Assert.Empty(resolver.StockResolveCalls);
            Assert.Empty(failures);

            player.HandleFileLoaded();
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("seek|120|absolute+exact"),
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pEndErr);
            Marshal.FreeCoTaskMem(pLog);
            Marshal.FreeCoTaskMem(pText);
            Marshal.FreeCoTaskMem(pLevel);
            Marshal.FreeCoTaskMem(pPrefix);
            Marshal.FreeCoTaskMem(pProp);
            Marshal.FreeCoTaskMem(pPropData);
            Marshal.FreeCoTaskMem(pPropName);
        }
    }

    [Fact]
    public void ExpiredStream_WhenRefreshAlsoFails_PublishesFailureWithoutLooping()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-stale.webm", null, "1080p",
            DateTimeOffset.UtcNow.AddMinutes(-5), null));

        var endErr = new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, 1, 0, 0);
        var pEndErr = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventEndFile>());
        Marshal.StructureToPtr(endErr, pEndErr, false);

        try
        {
            using var player = new LibMpvPlayer(
                native, action => action(), resolver, TimeSpan.FromMilliseconds(50));
            var failures = new ConcurrentQueue<string>();
            player.PlaybackFailed += (_, msg) => failures.Enqueue(msg);

            // Initially return expiring stream on forceRefresh:false, then fresh on forceRefresh:true
            // After load, fail twice with EndFile(Error) without HandleFileLoaded -> second error must fail without retrying again.
            resolver.SetForceRefreshMedia("vid1_123456", new ResolvedMedia(
                "https://cdn.example.com/vid1-fresh.webm", null, "1080p",
                DateTimeOffset.UtcNow.AddHours(6), null));

            player.Load(new PlaybackRequest([Video("vid1_123456")]), new AppPreferences());
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-fresh.webm|replace"),
                TimeSpan.FromSeconds(2)));
            Assert.Contains(("vid1_123456", "Best", true), resolver.ResolveCalls);

            // Simulate error on fresh stream -> triggers reactive retry once
            var pPrefix = Marshal.StringToCoTaskMemUTF8("ffmpeg");
            var pLevel = Marshal.StringToCoTaskMemUTF8("error");
            var pText = Marshal.StringToCoTaskMemUTF8("HTTP error 403 Forbidden\n");
            var logMsg = new LibMpvEventLogMessage(pPrefix, pLevel, pText, LibMpvLogLevel.Error);
            var pLog = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventLogMessage>());
            Marshal.StructureToPtr(logMsg, pLog, false);
            try
            {
                native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.LogMessage, 0, 0, pLog));
                native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.EndFile, 0, 0, pEndErr));
                Assert.True(SpinWait.SpinUntil(
                    () => resolver.ResolveCalls.Count(c => c.ForceRefresh) >= 2,
                    TimeSpan.FromSeconds(2)));
                Assert.True(SpinWait.SpinUntil(
                    () => native.EntryId == 2, TimeSpan.FromSeconds(2)));

                // Second immediate error without FileLoaded must publish failure and NOT retry a third time
                native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.LogMessage, 0, 0, pLog));
                var secondError = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventEndFile>());
                try
                {
                    Marshal.StructureToPtr(new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, 2, 0, 0),
                        secondError, false);
                    native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.EndFile, 0, 0, secondError));
                    Assert.True(SpinWait.SpinUntil(() => !failures.IsEmpty, TimeSpan.FromSeconds(2)));
                }
                finally
                {
                    Marshal.FreeCoTaskMem(secondError);
                }

                Assert.Equal(2, resolver.ResolveCalls.Count(c => c.ForceRefresh));
            }
            finally
            {
                Marshal.FreeCoTaskMem(pLog);
                Marshal.FreeCoTaskMem(pText);
                Marshal.FreeCoTaskMem(pLevel);
                Marshal.FreeCoTaskMem(pPrefix);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(pEndErr);
        }
    }

    [Fact]
    public void EndFile_EofWhenAutoAdvanceDisabled_DoesNotAdvance()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1.webm", null, "1080p", DateTimeOffset.UtcNow.AddHours(6), null));
        resolver.SetMedia("vid2_123456", new ResolvedMedia(
            "https://cdn.example.com/vid2.webm", null, "1080p", DateTimeOffset.UtcNow.AddHours(6), null));

        var endEof = new LibMpvEventEndFile(LibMpvEndFileReason.Eof, 0, 1, 0, 0);
        var pEndEof = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventEndFile>());
        Marshal.StructureToPtr(endEof, pEndEof, false);
        try
        {
            using var player = new LibMpvPlayer(native, action => action(), resolver);
            player.Load(new PlaybackRequest([Video("vid1_123456"), Video("vid2_123456")]),
                new AppPreferences { AutoAdvanceNextVideo = false });
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1.webm|replace"),
                TimeSpan.FromSeconds(2)));
            Assert.Contains(("keep-open", "always"), native.StringProperties);

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.EndFile, 0, 0, pEndEof));
            Assert.True(SpinWait.SpinUntil(() => native.EventsToYield.IsEmpty, TimeSpan.FromSeconds(2)));
            Thread.Sleep(50);

            Assert.DoesNotContain("loadfile|https://cdn.example.com/vid2.webm|replace", native.Commands);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pEndEof);
        }
    }

    [Fact]
    public async Task Load_WithFutureAvailableAt_RaisesStreamDelayDetectedAndWaitsBeforeLoadfile()
    {
        var native = new RecordingNative();
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-delayed.webm",
            null,
            "1080p",
            DateTimeOffset.UtcNow.AddHours(6),
            null,
            AvailableAt: DateTimeOffset.UtcNow.AddHours(1)));
        var delayDetected = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var player = new LibMpvPlayer(
            native,
            action => action(),
            resolver,
            streamAvailabilityWait: (_, _) =>
            {
                waitStarted.TrySetResult();
                return releaseWait.Task;
            });
        player.StreamDelayDetected += (_, delay) => delayDetected.TrySetResult(delay);

        player.Load(new PlaybackRequest([Video("vid1_123456")]), new AppPreferences());

        var delay = await delayDetected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(delay > TimeSpan.Zero);
        Assert.DoesNotContain("loadfile|https://cdn.example.com/vid1-delayed.webm|replace", native.Commands);

        releaseWait.SetResult();
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-delayed.webm|replace"),
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void FreshStream_OnImmediateHttp403Error_AppliesRetryBackoffAndRaisesStreamDelayDetected()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-early.webm",
            null,
            "1080p",
            DateTimeOffset.UtcNow.AddHours(6),
            null));
        resolver.SetForceRefreshMedia("vid1_123456", new ResolvedMedia(
            "https://cdn.example.com/vid1-ready.webm",
            null,
            "1080p",
            DateTimeOffset.UtcNow.AddHours(6),
            null));

        var pPrefix = Marshal.StringToCoTaskMemUTF8("ffmpeg");
        var pLevel = Marshal.StringToCoTaskMemUTF8("error");
        var pText = Marshal.StringToCoTaskMemUTF8("HTTP error 403 Forbidden\n");
        var logMsg = new LibMpvEventLogMessage(pPrefix, pLevel, pText, LibMpvLogLevel.Error);
        var pLog = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventLogMessage>());
        Marshal.StructureToPtr(logMsg, pLog, false);

        var endErr = new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, 1, 0, 0);
        var pEndErr = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventEndFile>());
        Marshal.StructureToPtr(endErr, pEndErr, false);

        try
        {
            using var player = new LibMpvPlayer(
                native, action => action(), resolver, TimeSpan.FromMilliseconds(200));
            var detectedDelays = new ConcurrentQueue<TimeSpan>();
            player.StreamDelayDetected += (_, d) => detectedDelays.Enqueue(d);

            player.Load(new PlaybackRequest([Video("vid1_123456")]), new AppPreferences());
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-early.webm|replace"),
                TimeSpan.FromSeconds(2)));

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.LogMessage, 0, 0, pLog));
            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.EndFile, 0, 0, pEndErr));

            Assert.True(SpinWait.SpinUntil(() => !detectedDelays.IsEmpty, TimeSpan.FromSeconds(2)));
            Assert.Contains(TimeSpan.FromMilliseconds(200), detectedDelays);
            Assert.True(SpinWait.SpinUntil(
                () => native.Commands.Contains("loadfile|https://cdn.example.com/vid1-ready.webm|replace"),
                TimeSpan.FromSeconds(2)));
            Assert.Contains("vid1_123456", resolver.InvalidatedIds);
            Assert.Equal(("vid1_123456", "Best", true), resolver.ResolveCalls.Last());
            Assert.Empty(resolver.StockResolveCalls);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pEndErr);
            Marshal.FreeCoTaskMem(pLog);
            Marshal.FreeCoTaskMem(pText);
            Marshal.FreeCoTaskMem(pLevel);
            Marshal.FreeCoTaskMem(pPrefix);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FastStartup_OnHttp403_ResolvesStockOnceBeforeWaitingOnItsAvailability(
        bool hasFastAvailability)
    {
        const string videoId = "vid1_123456";
        const string fastUrl = "https://cdn.example.com/fast.webm";
        const string stockUrl = "https://cdn.example.com/stock.webm";
        var native = new RecordingNative();
        var now = DateTimeOffset.UtcNow;
        var resolver = new FakeMediaResolver
        {
            StockMedia = new ResolvedMedia(stockUrl, null, "1080p", now.AddHours(6), null,
                AvailableAt: now.AddHours(1))
        };
        resolver.SetMedia(videoId, new ResolvedMedia(fastUrl, null, "1080p", now.AddHours(6), null,
            AvailableAt: hasFastAvailability ? now.AddHours(1) : null) { UsedExperimentalFastStartup = true });

        var stockWaitStarted = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStockWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = 0;
        using var player = new LibMpvPlayer(native, action => action(), resolver,
            streamAvailabilityWait: (delay, token) =>
            {
                if (hasFastAvailability && Interlocked.Increment(ref waits) == 1)
                    return Task.CompletedTask; // Simulate completing the initial fast-path wait.
                stockWaitStarted.TrySetResult(delay);
                return releaseStockWait.Task.WaitAsync(token);
            });
        var failures = new ConcurrentQueue<string>();
        player.PlaybackFailed += (_, detail) => failures.Enqueue(detail);

        player.Load(new PlaybackRequest([Video(videoId)]), new AppPreferences());
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains($"loadfile|{fastUrl}|replace"), TimeSpan.FromSeconds(2)));
        SendEvent(player, LibMpvEventId.StartFile, new LibMpvEventStartFile(1));
        SendHttp403(player, 1, true);

        Assert.Equal(TimeSpan.FromSeconds(30), await stockWaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal((videoId, "Best"), Assert.Single(resolver.StockResolveCalls));
        Assert.DoesNotContain($"loadfile|{stockUrl}|replace", native.Commands);
        Assert.Empty(failures);

        releaseStockWait.SetResult();
        Assert.True(SpinWait.SpinUntil(
            () => native.Commands.Contains($"loadfile|{stockUrl}|replace"), TimeSpan.FromSeconds(2)));
        SendEvent(player, LibMpvEventId.StartFile, new LibMpvEventStartFile(2));
        SendHttp403(player, 2, false);

        Assert.Single(failures);
        Assert.Equal(videoId, Assert.Single(resolver.InvalidatedIds));
        Assert.Equal((videoId, "Best", false), Assert.Single(resolver.ResolveCalls));
        Assert.Single(resolver.StockResolveCalls);
    }

    private static void SendHttp403(LibMpvPlayer player, long entryId, bool followedByGenericError)
    {
        var prefix = Marshal.StringToCoTaskMemUTF8("ffmpeg");
        var level = Marshal.StringToCoTaskMemUTF8("error");
        var status = Marshal.StringToCoTaskMemUTF8("HTTP error 403 Forbidden\n");
        var generic = followedByGenericError
            ? Marshal.StringToCoTaskMemUTF8("Failed to open stream.\n")
            : 0;
        try
        {
            SendEvent(player, LibMpvEventId.LogMessage,
                new LibMpvEventLogMessage(prefix, level, status, LibMpvLogLevel.Error));
            if (generic != 0)
                SendEvent(player, LibMpvEventId.LogMessage,
                    new LibMpvEventLogMessage(prefix, level, generic, LibMpvLogLevel.Error));
            SendEvent(player, LibMpvEventId.EndFile,
                new LibMpvEventEndFile(LibMpvEndFileReason.Error, -1, entryId, 0, 0));
        }
        finally
        {
            Marshal.FreeCoTaskMem(generic);
            Marshal.FreeCoTaskMem(status);
            Marshal.FreeCoTaskMem(level);
            Marshal.FreeCoTaskMem(prefix);
        }
    }

    [Fact]
    public void ConstructorObservesBufferingProperties()
    {
        var native = new RecordingNative();
        using var player = new LibMpvPlayer(native, action => action());

        Assert.Contains(native.ObservedProperties, p => p.Name == "paused-for-cache" && p.Format == LibMpvFormat.Flag);
        Assert.Contains(native.ObservedProperties,
            p => p.Name == "cache-buffering-state" && p.Format == LibMpvFormat.Int64);
    }

    [Fact]
    public void LibMpvPlaybackStateTracksBufferingDefaultsAndValues()
    {
        var defaultState = new LibMpvPlaybackState(0, TimeSpan.Zero, TimeSpan.FromMinutes(2), false, false, 100, 1,
            true, true, false, [], []);
        Assert.False(defaultState.IsBuffering);
        Assert.Equal(0, defaultState.BufferingPercent);

        var bufferingState = defaultState with { IsBuffering = true, BufferingPercent = 65 };
        Assert.True(bufferingState.IsBuffering);
        Assert.Equal(65, bufferingState.BufferingPercent);
    }

    [Fact]
    public void ConstructorObservesHardwareDecodingCurrentProperty()
    {
        var native = new RecordingNative();
        using var player = new LibMpvPlayer(native, action => action());

        Assert.Contains(native.ObservedProperties,
            p => p.Name == "hwdec-current" && p.Format == LibMpvFormat.String);
    }

    [Fact]
    public void ConstructorConfiguresChunkedRangeRequestOptionsAndToleratesUnsupportedOptionalOptions()
    {
        var native = new RecordingNative
        {
            UnsupportedOptionNames = ["curl-max-request-size"]
        };
        using var player = new LibMpvPlayer(native, action => action());

        Assert.True(player.IsAvailable);
        Assert.Contains(("curl-max-request-size", "10485760"), native.OptionStrings);
        Assert.Contains(("stream-lavf-o", "request_size=10485760"), native.OptionStrings);
    }

    [Fact]
    public void FileLoadedEventQueriesHardwareDecodingStatus()
    {
        var native = new RecordingNative();
        native.ReadProperties["hwdec-current"] = "vaapi";
        using var player = new LibMpvPlayer(native, action => action());

        player.HandleFileLoaded();

        Assert.Contains("hwdec-current", native.QueriedProperties);
    }

    [Fact]
    public void VideoReconfigEventQueriesHardwareDecodingStatus()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        native.ReadProperties["hwdec-current"] = "vaapi";
        using var player = new LibMpvPlayer(native, action => action());

        native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.VideoReconfig, 0, 0, 0));

        Assert.True(SpinWait.SpinUntil(
            () => native.QueriedProperties.Contains("hwdec-current"),
            TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void ResolveNativeDisplayParamRunsSafely()
    {
        var (paramType, handle) = LibMpvNative.ResolveNativeDisplayParam();
        Assert.True(paramType is 0 or 8 or 9);
        if (paramType == 0)
            Assert.Equal(0, handle);
        else
            Assert.NotEqual(0, handle);
    }

    [Fact]
    public void NativeDisplayResolverOverrideAllowsMockingWaylandOrX11()
    {
        try
        {
            LibMpvNative.NativeDisplayResolverOverride = () => (9, 0x12345);
            var (paramType, handle) = LibMpvNative.NativeDisplayResolverOverride();
            Assert.Equal(9, paramType);
            Assert.Equal(0x12345, handle);

            LibMpvNative.NativeDisplayResolverOverride = () => (8, 0x67890);
            (paramType, handle) = LibMpvNative.NativeDisplayResolverOverride();
            Assert.Equal(8, paramType);
            Assert.Equal(0x67890, handle);
        }
        finally
        {
            LibMpvNative.NativeDisplayResolverOverride = null;
        }
    }

    [Fact]
    public void PropertyChangeEventForHwdecCurrentQueriesHardwareDecodingStatus()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        native.ReadProperties["hwdec-current"] = "nvdec";
        using var player = new LibMpvPlayer(native, action => action());

        var nameBytes = Encoding.UTF8.GetBytes("hwdec-current\0");
        var valueBytes = Encoding.UTF8.GetBytes("nvdec\0");
        var nameHandle = GCHandle.Alloc(nameBytes, GCHandleType.Pinned);
        var valueHandle = GCHandle.Alloc(valueBytes, GCHandleType.Pinned);
        var propertyStruct = new LibMpvEventProperty(
            nameHandle.AddrOfPinnedObject(),
            LibMpvFormat.String,
            valueHandle.AddrOfPinnedObject());
        var structHandle = GCHandle.Alloc(propertyStruct, GCHandleType.Pinned);

        try
        {
            native.EventsToYield.Enqueue(new LibMpvEvent(
                (int)LibMpvEventId.PropertyChange,
                0,
                0,
                structHandle.AddrOfPinnedObject()));

            Assert.True(SpinWait.SpinUntil(
                () => native.QueriedProperties.Contains("hwdec-current"),
                TimeSpan.FromSeconds(2)));
        }
        finally
        {
            structHandle.Free();
            valueHandle.Free();
            nameHandle.Free();
        }
    }

    [Theory]
    [InlineData("ffmpeg", "Waiting 4.00 seconds for the stream to become available...", 4.0)]
    [InlineData("stream", "Waiting 12.5 seconds for the stream to become available...", 12.5)]
    [InlineData("hls", "Waiting 2 seconds for the stream to become available", 2.0)]
    [InlineData("dash", "Waiting 4,50 seconds for the stream to become available...", 4.5)]
    [InlineData("other_prefix", "Waiting 3.00 seconds for the stream to become available...", 3.0)]
    public void TryParseStreamDelay_ParsesValidMessages(string prefix, string message, double expectedSeconds)
    {
        var result = LibMpvPlayer.TryParseStreamDelay(prefix, message, out var delay);

        Assert.True(result);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Theory]
    [InlineData("stream", "Waiting 0 seconds for the stream to become available")]
    [InlineData("stream", "Waiting -2.5 seconds for the stream to become available")]
    [InlineData("stream", "Some other log message from stream")]
    [InlineData("ffmpeg", "Waiting 5 seconds for something else")]
    [InlineData("", "")]
    public void TryParseStreamDelay_RejectsInvalidMessages(string prefix, string message)
    {
        var result = LibMpvPlayer.TryParseStreamDelay(prefix, message, out var delay);

        Assert.False(result);
        Assert.Equal(TimeSpan.Zero, delay);
    }

    [Fact]
    public void LogMessageWithStreamDelay_FiresStreamDelayDetectedEvent()
    {
        var native = new RecordingNative { KeepEventLoopAlive = true };
        var pPrefix = Marshal.StringToCoTaskMemUTF8("ffmpeg");
        var pLevel = Marshal.StringToCoTaskMemUTF8("info");
        var pText = Marshal.StringToCoTaskMemUTF8("Waiting 4.00 seconds for the stream to become available...\n");
        var logMessage = new LibMpvEventLogMessage(pPrefix, pLevel, pText, LibMpvLogLevel.Info);
        var pLog = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventLogMessage>());
        Marshal.StructureToPtr(logMessage, pLog, false);

        try
        {
            using var player = new LibMpvPlayer(native, action => action());
            var delayDetected = false;
            var detectedDuration = TimeSpan.Zero;
            player.StreamDelayDetected += (_, duration) =>
            {
                delayDetected = true;
                detectedDuration = duration;
            };

            native.EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.LogMessage, 0, 0, pLog));

            Assert.True(SpinWait.SpinUntil(() => delayDetected, TimeSpan.FromSeconds(2)));
            Assert.Equal(TimeSpan.FromSeconds(4.0), detectedDuration);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pPrefix);
            Marshal.FreeCoTaskMem(pLevel);
            Marshal.FreeCoTaskMem(pText);
            Marshal.FreeCoTaskMem(pLog);
        }
    }

    [Fact]
    public void Initialization_SetsVolumeMaxTo100()
    {
        var native = new RecordingNative();
        using var player = new LibMpvPlayer(native, action => action());

        Assert.Contains(("volume-max", "100"), native.OptionStrings);
    }

    private static VideoSummary Video(string id)
    {
        return new VideoSummary(id, id, "Channel", TimeSpan.FromMinutes(3), "", false);
    }

    private sealed class RecordingNative : ILibMpvNativeApi
    {
        private readonly ConcurrentQueue<nint> _startEvents = [];
        private long _entryId;
        public string? RejectedCommand { get; set; }
        public Action? OnRejectedCommand { get; set; }
        public ConcurrentQueue<string> Commands { get; } = [];
        public ConcurrentQueue<(string Name, string Value)> OptionStrings { get; } = [];
        public ConcurrentQueue<(string Name, string Value)> StringProperties { get; } = [];
        public ConcurrentQueue<(string Name, bool Value)> FlagProperties { get; } = [];
        public ConcurrentQueue<(string Name, LibMpvFormat Format)> ObservedProperties { get; } = [];
        public ConcurrentQueue<string> QueriedProperties { get; } = [];
        public ManualResetEventSlim? BlockCommandEvent { get; set; }
        public ManualResetEventSlim? CommandStartedEvent { get; set; }
        public Dictionary<string, string> ReadProperties { get; } = [];
        public HashSet<string> UnsupportedOptionNames { get; init; } = new(StringComparer.Ordinal);
        public string? RequestedLogLevel { get; private set; }
        public bool KeepEventLoopAlive { get; set; }
        public ConcurrentQueue<LibMpvEvent> EventsToYield { get; } = [];
        public long EntryId => Volatile.Read(ref _entryId);

        public int ClearFramebufferCount { get; private set; }
        public int RenderCount { get; private set; }
        public bool IsAvailable => true;
        public string? AvailabilityError => null;

        public nint Create()
        {
            return 1;
        }

        public int SetOptionString(nint handle, string name, string value)
        {
            OptionStrings.Enqueue((name, value));
            return UnsupportedOptionNames.Contains(name) ? -8 : 0;
        }

        public int Initialize(nint handle)
        {
            return 0;
        }

        public int ObserveProperty(nint handle, ulong replyUserdata, string name, LibMpvFormat format)
        {
            ObservedProperties.Enqueue((name, format));
            return 0;
        }

        public int RequestLogMessages(nint handle, string minLevel)
        {
            RequestedLogLevel = minLevel;
            return 0;
        }

        public LibMpvEvent WaitEvent(nint handle, double timeout)
        {
            if (EventsToYield.TryDequeue(out var ev)) return ev;
            if (KeepEventLoopAlive) return new LibMpvEvent((int)LibMpvEventId.None, 0, 0, 0);
            return new LibMpvEvent((int)LibMpvEventId.Shutdown, 0, 0, 0);
        }


        public int SetPropertyString(nint handle, string name, string value)
        {
            StringProperties.Enqueue((name, value));
            return 0;
        }

        public int SetPropertyDouble(nint handle, string name, double value)
        {
            return 0;
        }

        public int SetPropertyFlag(nint handle, string name, bool value)
        {
            FlagProperties.Enqueue((name, value));
            return 0;
        }

        public int SetPropertyInt64(nint handle, string name, long value)
        {
            return 0;
        }

        public string? GetPropertyString(nint handle, string name)
        {
            QueriedProperties.Enqueue(name);
            if (name == "playlist/0/id")
                return EntryId.ToString(CultureInfo.InvariantCulture);
            return ReadProperties.GetValueOrDefault(name);
        }

        public int Command(nint handle, params string[] arguments)
        {
            if (arguments[0] == RejectedCommand)
            {
                OnRejectedCommand?.Invoke();
                return -1;
            }

            if (arguments[0] == "loadfile")
            {
                var entryId = _entryId + 1;
                if (KeepEventLoopAlive)
                {
                    var pointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<LibMpvEventStartFile>());
                    Marshal.StructureToPtr(new LibMpvEventStartFile(entryId), pointer, false);
                    _startEvents.Enqueue(pointer);
                    EventsToYield.Enqueue(new LibMpvEvent((int)LibMpvEventId.StartFile, 0, 0, pointer));
                }

                Volatile.Write(ref _entryId, entryId);
            }

            Commands.Enqueue(string.Join('|', arguments));
            CommandStartedEvent?.Set();
            BlockCommandEvent?.Wait();
            return 0;
        }


        public void Wakeup(nint handle)
        {
        }

        public string ErrorString(int error)
        {
            return $"error {error}";
        }

        public int CreateRenderContext(out nint context, nint handle)
        {
            context = 2;
            return 0;
        }

        public void SetRenderUpdateCallback(nint context, nint callback, nint callbackData)
        {
        }

        public int GetFramebufferBinding()
        {
            return 0;
        }

        public void ClearFramebuffer()
        {
            ClearFramebufferCount++;
        }

        public int Render(nint context, int framebuffer, int width, int height)
        {
            RenderCount++;
            return 0;
        }

        public void FreeRenderContext(nint context)
        {
        }

        public void Destroy(nint handle)
        {
        }

        public void Dispose()
        {
            while (_startEvents.TryDequeue(out var pointer))
                Marshal.FreeCoTaskMem(pointer);
        }
    }
}