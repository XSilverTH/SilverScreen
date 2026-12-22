using System.Diagnostics;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class PlaybackTests
{
    [Fact]
    public async Task ExternalMpv_FastExtractionFailure_RelaunchesUsingFreshStockMedia()
    {
        const string videoId = "dQw4w9WgXcQ";
        const string directUrl = "https://cdn.example.com/stock.webm";
        const string audioUrl = "https://cdn.example.com/stock-audio.webm";
        const string userAgent = "StockPlayer";
        var directory = Directory.CreateTempSubdirectory("silverscreen-mpv-test-");
        try
        {
            var executable = Path.Combine(directory.FullName, "fake-mpv");
            var launchLog = Path.Combine(directory.FullName, "stock-arguments");
            await File.WriteAllTextAsync(executable, $$"""
                                                       #!/bin/sh
                                                       for arg in "$@"; do
                                                           if [ "$arg" = "{{directUrl}}" ]; then
                                                               printf '%s\n' "$@" > "${0%/*}/arguments.tmp"
                                                               mv "${0%/*}/arguments.tmp" "${0%/*}/stock-arguments"
                                                               exit 0
                                                           fi
                                                       done
                                                       exit 1
                                                       """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var resolver = new FakeMediaResolver
            {
                StockMedia = new ResolvedMedia(directUrl, audioUrl, "Best", null, null, UserAgent: userAgent)
            };
            using var service = new ExternalMpvPlaybackService(
                new TestPreferences(new AppPreferences { MpvExecutablePath = executable }), mediaResolver: resolver);

            Assert.Equal("Opening in MPV.", await service.PlayAsync(new PlaybackRequest([CreateVideo(videoId)])));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(launchLog))
                await Task.Delay(10, timeout.Token);

            var arguments = await File.ReadAllLinesAsync(launchLog, timeout.Token);
            Assert.Contains(directUrl, arguments);
            Assert.Contains($"--audio-file={audioUrl}", arguments);
            Assert.Contains($"--user-agent={userAgent}", arguments);
            Assert.DoesNotContain(PlaybackRequest.BuildWatchUrl(videoId), arguments);
            Assert.Equal((videoId, (string?)null), Assert.Single(resolver.StockResolveCalls));
            Assert.Empty(resolver.ResolveCalls);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task FallbackAvailabilityWait_CappedWaitReturnsUnavailableUntilDue()
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);
        var clock = new ManualTimeProvider(start);
        var result = ExternalMpvPlaybackService.WaitForFallbackAvailabilityAsync(
            start + TimeSpan.FromSeconds(45), clock);

        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(await result);
        Assert.Equal(start + TimeSpan.FromSeconds(30), clock.GetUtcNow());
    }

    [Fact]
    public async Task FallbackAvailabilityWait_WithinCapReturnsReadyOnlyWhenDue()
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);
        var clock = new ManualTimeProvider(start);
        var result = ExternalMpvPlaybackService.WaitForFallbackAvailabilityAsync(
            start + TimeSpan.FromSeconds(20), clock);

        clock.Advance(TimeSpan.FromSeconds(19));
        Assert.False(result.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await result);
        Assert.Equal(start + TimeSpan.FromSeconds(20), clock.GetUtcNow());
    }

    [Fact]
    public void ActivePlaybackLifecycleRestoresTheMostRecentRemainingSession()
    {
        var presence = new TrackingPresence();
        var service = new ExternalMpvPlaybackService(new TestPreferences(), null, presence);
        var firstRequest = new PlaybackRequest([CreateVideo("abc123_X-yZ")]);
        var secondRequest = new PlaybackRequest([CreateVideo("dQw4w9WgXcQ")]);
        var thirdRequest = new PlaybackRequest([CreateVideo("M7lc1UVf-VE")]);
        var firstStartedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var secondStartedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var thirdStartedAt = DateTimeOffset.UtcNow;

        var firstId = service.RegisterActivePlayback(firstRequest);
        service.UpdateActivePlayback(firstId, PlayingState(firstStartedAt));
        var secondId = service.RegisterActivePlayback(secondRequest);
        service.UpdateActivePlayback(secondId, PlayingState(secondStartedAt));
        var thirdId = service.RegisterActivePlayback(thirdRequest);
        service.UpdateActivePlayback(thirdId, PlayingState(thirdStartedAt));
        service.CompleteActivePlayback(secondId);

        Assert.Equal(3, presence.SetCalls.Count);
        Assert.Equal(thirdRequest, presence.SetCalls[^1].Request);

        service.CompleteActivePlayback(thirdId);

        Assert.Equal(firstRequest, presence.SetCalls[^1].Request);
        Assert.Equal(firstStartedAt, presence.SetCalls[^1].State.ObservedAt);

        service.CompleteActivePlayback(firstId);
        Assert.Equal(1, presence.ClearCount);
        service.CompleteActivePlayback(999);
        Assert.Equal(1, presence.ClearCount);
    }

    [Fact]
    public void PlaybackCoordinator_TracksActivePlaybackTelemetryAndPresence()
    {
        var presence = new TrackingPresence();
        var telemetry = new TrackingTelemetry();
        using var coordinator = new PlaybackCoordinator(null, presence, telemetry);

        var request = new PlaybackRequest([CreateVideo("vid1"), CreateVideo("vid2")]);
        var playbackId = coordinator.RegisterActivePlayback(request);
        Assert.True(playbackId > 0);
        Assert.Single(telemetry.Sessions);
        Assert.Equal(request, telemetry.Sessions[0].Request);

        var state = PlayingState(DateTimeOffset.UtcNow);
        coordinator.UpdateActivePlayback(playbackId, state);

        Assert.Single(presence.SetCalls);
        Assert.Equal(request, presence.SetCalls[0].Request);
        Assert.Equal(state, presence.SetCalls[0].State);

        Assert.Single(telemetry.Sessions[0].Session.Updates);
        Assert.Equal(state, telemetry.Sessions[0].Session.Updates[0]);
    }

    [Fact]
    public void PlaybackCoordinator_QueueEditsKeepPresenceAndTelemetryOnCurrentVideo()
    {
        var presence = new TrackingPresence();
        var telemetry = new TrackingTelemetry();
        using var coordinator = new PlaybackCoordinator(null, presence, telemetry);
        var first = CreateVideo("vid1");
        var current = CreateVideo("vid2");
        var appended = CreateVideo("vid3");
        var playbackId = coordinator.RegisterActivePlayback(new PlaybackRequest([first, current]));

        coordinator.UpdateActivePlayback(playbackId, new PlaybackPresenceState(
            1, TimeSpan.FromSeconds(12), TimeSpan.FromMinutes(3), false, 1, DateTimeOffset.UtcNow));
        var reordered = new PlaybackRequest([current, first, appended]);
        coordinator.UpdateActivePlaybackQueue(playbackId, reordered, 0);

        var presenceUpdate = Assert.Single(presence.SetCalls.Skip(1));
        Assert.Equal(reordered, presenceUpdate.Request);
        Assert.Equal(0, presenceUpdate.State.PlaylistIndex);
        var session = Assert.Single(telemetry.Sessions).Session;
        var queueUpdate = Assert.Single(session.QueueUpdates);
        Assert.Equal(reordered, queueUpdate.Request);
        Assert.Equal(0, queueUpdate.CurrentIndex);

        coordinator.UpdateActivePlayback(playbackId, new PlaybackPresenceState(
            0, TimeSpan.FromSeconds(13), TimeSpan.FromMinutes(3), false, 1, DateTimeOffset.UtcNow));
        Assert.Equal(0, session.Updates[^1].PlaylistIndex);
    }

    [Fact]
    public void PlaybackCoordinator_RestoresMostRecentPlaybackPresenceOnCompletion()
    {
        var presence = new TrackingPresence();
        using var coordinator = new PlaybackCoordinator(null, presence);

        var req1 = new PlaybackRequest([CreateVideo("vid1")]);
        var req2 = new PlaybackRequest([CreateVideo("vid2")]);
        var req3 = new PlaybackRequest([CreateVideo("vid3")]);

        var time1 = DateTimeOffset.UtcNow.AddMinutes(-2);
        var time2 = DateTimeOffset.UtcNow.AddMinutes(-1);
        var time3 = DateTimeOffset.UtcNow;

        var id1 = coordinator.RegisterActivePlayback(req1);
        coordinator.UpdateActivePlayback(id1, PlayingState(time1));

        var id2 = coordinator.RegisterActivePlayback(req2);
        coordinator.UpdateActivePlayback(id2, PlayingState(time2));

        var id3 = coordinator.RegisterActivePlayback(req3);
        coordinator.UpdateActivePlayback(id3, PlayingState(time3));

        coordinator.CompleteActivePlayback(id2);
        Assert.Equal(req3, presence.SetCalls[^1].Request);

        coordinator.CompleteActivePlayback(id3);
        Assert.Equal(req1, presence.SetCalls[^1].Request);
        Assert.Equal(time1, presence.SetCalls[^1].State.ObservedAt);

        coordinator.CompleteActivePlayback(id1);
        Assert.Equal(1, presence.ClearCount);
    }

    [Fact]
    public void PlaybackCoordinator_PlaylistHelpers_ResolvesVideosAndQueueChanges()
    {
        var v1 = CreateVideo("vid1");
        var v2 = CreateVideo("vid2");
        var request = new PlaybackRequest([v1, v2]);

        Assert.Equal(v1, PlaybackCoordinator.GetVideoAt(request, 0));
        Assert.Equal(v2, PlaybackCoordinator.GetVideoAt(request, 1));
        Assert.Null(PlaybackCoordinator.GetVideoAt(request, -1));
        Assert.Null(PlaybackCoordinator.GetVideoAt(request, 2));
        Assert.Null(PlaybackCoordinator.GetVideoAt(null, 0));

        Assert.True(PlaybackCoordinator.TryResolveVideoChange(request, 0, "vid1", 1, out var resolvedVideo,
            out var changed));
        Assert.Equal(v2, resolvedVideo);
        Assert.True(changed);

        Assert.True(PlaybackCoordinator.TryResolveVideoChange(request, 0, "vid1", 0, out var sameVideo,
            out var sameChanged));
        Assert.Equal(v1, sameVideo);
        Assert.False(sameChanged);

        Assert.False(PlaybackCoordinator.TryResolveVideoChange(request, 0, "vid1", 5, out _, out _));

        var v3 = CreateVideo("vid3");
        var updated = PlaybackCoordinator.UpdateQueue([v1, v2, v3]);
        Assert.Equal(3, updated.Videos.Length);
        Assert.Equal("vid3", updated.Videos[2].Id);
    }

    [Fact]
    public void PlaybackCoordinator_Dispose_DisposesActiveTelemetrySessionsAndClearsPresence()
    {
        var presence = new TrackingPresence();
        var telemetry = new TrackingTelemetry();
        var coordinator = new PlaybackCoordinator(null, presence, telemetry);

        var request = new PlaybackRequest([CreateVideo("vid1")]);
        coordinator.RegisterActivePlayback(request);

        Assert.Single(telemetry.Sessions);
        Assert.False(telemetry.Sessions[0].Session.IsDisposed);

        coordinator.Dispose();

        Assert.True(telemetry.Sessions[0].Session.IsDisposed);
        Assert.Equal(1, presence.ClearCount);
    }


    [Fact]
    public void MpvIpcProtocolAppliesObservedPlaybackProperties()
    {
        var state = PlaybackPresenceState.CreateInitial(DateTimeOffset.UtcNow);

        Assert.True(MpvIpcPlaybackProtocol.TryApply(
            """{"request_id":100,"data":42.5}""", ref state, out var positionProperty));
        Assert.Equal("time-pos", positionProperty);
        Assert.True(MpvIpcPlaybackProtocol.TryApply(
            """{"event":"property-change","name":"pause","data":false}""", ref state, out var pauseProperty));
        Assert.Equal("pause", pauseProperty);
        Assert.True(MpvIpcPlaybackProtocol.TryApply(
            """{"event":"property-change","name":"duration","data":180}""", ref state, out _));
        Assert.True(MpvIpcPlaybackProtocol.TryApply(
            """{"event":"property-change","name":"playlist-pos","data":1}""", ref state, out _));

        Assert.Equal(TimeSpan.FromSeconds(42.5), state.Position);
        Assert.Equal(TimeSpan.FromMinutes(3), state.Duration);

        // Verify pause remains authority: position change does not clear paused flag
        state = state with { IsPaused = true };
        Assert.True(MpvIpcPlaybackProtocol.TryApply(
            """{"request_id":100,"data":55.0}""", ref state, out var newPosProp));
        Assert.Equal("time-pos", newPosProp);
        Assert.Equal(TimeSpan.FromSeconds(55.0), state.Position);
        Assert.True(state.IsPaused);
        Assert.Equal(1, state.PlaylistIndex);
    }

    [Fact]
    public void DesktopPlaybackSnapshotUpdatesMprisForPlaylistPositions()
    {
        var video1 = CreateVideo("vid1");
        var video2 = CreateVideo("vid2");
        var video3 = CreateVideo("vid3");
        var request = new PlaybackRequest([video1, video2, video3]);

        var firstState = new MpvState(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(3), false, false,
            100, 1, true, true, false, false, 0, false, [], []);
        var firstSnapshot = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, firstState);
        Assert.True(firstSnapshot.CanGoNext);
        Assert.False(firstSnapshot.CanGoPrevious);
        Assert.Equal("Video vid1", firstSnapshot.Metadata["xesam:title"].GetString());

        var middleState = new MpvState(TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(3), false, false,
            100, 1, true, true, false, false, 0, false, [], []);
        var middleSnapshot = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 1, middleState);
        Assert.True(middleSnapshot.CanGoNext);
        Assert.True(middleSnapshot.CanGoPrevious);
        Assert.Equal("Video vid2", middleSnapshot.Metadata["xesam:title"].GetString());

        var lastState = new MpvState(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), false, false, 100,
            1, true, true, false, false, 0, false, [], []);
        var lastSnapshot = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 2, lastState);
        Assert.False(lastSnapshot.CanGoNext);
        Assert.True(lastSnapshot.CanGoPrevious);
        Assert.Equal("Video vid3", lastSnapshot.Metadata["xesam:title"].GetString());
    }

    [Fact]
    public void DesktopPlaybackSnapshot_WhenMuted_ReportsZeroVolume()
    {
        var video = CreateVideo("vid1");
        var request = new PlaybackRequest([video]);
        var mutedState = new MpvState(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(3), false, true,
            100, 1, true, true, false, false, 0, false, [], []);
        var snapshot = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, mutedState);
        Assert.Equal(0.0, snapshot.Volume);
    }

    [Fact]
    public void TryGetSeekedPosition_DetectsTrackJump()
    {
        var video1 = CreateVideo("vid1");
        var video2 = CreateVideo("vid2");
        var request = new PlaybackRequest([video1, video2]);

        var state1 = new MpvState(TimeSpan.FromSeconds(50), TimeSpan.FromMinutes(3), false, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot1 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, state1);

        var state2 = new MpvState(TimeSpan.FromSeconds(0), TimeSpan.FromMinutes(3), false, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot2 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 1, state2);

        Assert.True(DesktopMediaIntegration.TryGetSeekedPosition(snapshot1, snapshot2, out var seekedPosition));
        Assert.Equal(0, seekedPosition);
    }

    [Fact]
    public void TryGetSeekedPosition_DetectsAbsoluteSeekBackwardAndForward()
    {
        var video = CreateVideo("vid1");
        var request = new PlaybackRequest([video]);

        var state1 = new MpvState(TimeSpan.FromSeconds(50), TimeSpan.FromMinutes(3), false, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot1 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, state1);

        // Forward seek to 90 seconds
        var state2 = new MpvState(TimeSpan.FromSeconds(90), TimeSpan.FromMinutes(3), false, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot2 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, state2) with
        {
            Timestamp = snapshot1.Timestamp
        };

        Assert.True(DesktopMediaIntegration.TryGetSeekedPosition(snapshot1, snapshot2, out var seekedForward));
        Assert.Equal(90_000_000, seekedForward);

        // Backward seek to 10 seconds
        var state3 = new MpvState(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(3), false, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot3 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, state3) with
        {
            Timestamp = snapshot2.Timestamp
        };

        Assert.True(DesktopMediaIntegration.TryGetSeekedPosition(snapshot2, snapshot3, out var seekedBackward));
        Assert.Equal(10_000_000, seekedBackward);
    }

    [Fact]
    public void TryGetSeekedPosition_DetectsSeekWhilePaused()
    {
        var video = CreateVideo("vid1");
        var request = new PlaybackRequest([video]);

        var paused1 = new MpvState(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), true, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot1 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, paused1);

        var paused2 = new MpvState(TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(3), true, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot2 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, paused2);

        Assert.True(DesktopMediaIntegration.TryGetSeekedPosition(snapshot1, snapshot2, out var seeked));
        Assert.Equal(45_000_000, seeked);
    }

    [Fact]
    public void TryGetSeekedPosition_ReturnsFalseDuringNormalLinearPlayback()
    {
        var video = CreateVideo("vid1");
        var request = new PlaybackRequest([video]);

        var startTimestamp = Stopwatch.GetTimestamp();
        var state1 = new MpvState(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(3), false, false, 100, 1,
            true, true, false, false, 0, false, [], []);
        var snapshot1 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, state1) with
        {
            Timestamp = startTimestamp
        };

        // 100ms later in normal playback, position advanced by ~100ms
        var laterTimestamp = startTimestamp + (long)(Stopwatch.Frequency * 0.1);
        var state2 = new MpvState(TimeSpan.FromSeconds(10.1), TimeSpan.FromMinutes(3), false, false, 100,
            1, true, true, false, false, 0, false, [], []);
        var snapshot2 = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, state2) with
        {
            Timestamp = laterTimestamp
        };

        Assert.False(DesktopMediaIntegration.TryGetSeekedPosition(snapshot1, snapshot2, out _));
    }

    [Fact]
    public void TryGetSeekedPosition_EmitsOnResumeFromNonZeroPosition()
    {
        var video = CreateVideo("vid1");
        var request = new PlaybackRequest([video]);

        var resumeState = new MpvState(TimeSpan.FromSeconds(75), TimeSpan.FromMinutes(3), false, false,
            100, 1, true, true, false, false, 0, false, [], []);
        var resumeSnapshot = DesktopMediaIntegration.DesktopPlaybackSnapshot.Create(request, 0, resumeState);

        Assert.True(DesktopMediaIntegration.TryGetSeekedPosition(
            DesktopMediaIntegration.DesktopPlaybackSnapshot.Stopped, resumeSnapshot, out var position));
        Assert.Equal(75_000_000, position);
    }


    private static PlaybackPresenceState PlayingState(DateTimeOffset observedAt)
    {
        return new PlaybackPresenceState(0, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), false, 1, observedAt);
    }

    private static VideoSummary CreateVideo(string id, string? watchUrl = null)
    {
        return new VideoSummary(id, $"Video {id}", "Test Channel", TimeSpan.FromMinutes(3), "placeholder://test", false,
            watchUrl);
    }

    private sealed class TrackingPresence : IPlaybackPresenceService
    {
        public int ClearCount { get; private set; }
        public List<(PlaybackRequest Request, PlaybackPresenceState State)> SetCalls { get; } = [];

        public void SetPlaybackState(PlaybackRequest request, PlaybackPresenceState state)
        {
            SetCalls.Add((request, state));
        }

        public void Clear()
        {
            ClearCount++;
        }

        public void Dispose()
        {
        }
    }

    private sealed class TrackingTelemetry : IYouTubePlaybackTelemetryService
    {
        public List<(PlaybackRequest Request, TrackingTelemetrySession Session)> Sessions { get; } = [];

        public IYouTubePlaybackTelemetrySession Start(PlaybackRequest request)
        {
            var session = new TrackingTelemetrySession();
            Sessions.Add((request, session));
            return session;
        }

        public void Dispose()
        {
        }
    }

    private sealed class TrackingTelemetrySession : IYouTubePlaybackTelemetrySession
    {
        public List<PlaybackPresenceState> Updates { get; } = [];
        public List<(PlaybackRequest Request, int CurrentIndex)> QueueUpdates { get; } = [];
        public bool IsDisposed { get; private set; }

        public void UpdateQueue(PlaybackRequest request, int currentIndex)
        {
            QueueUpdates.Add((request, currentIndex));
        }

        public void UpdateState(PlaybackPresenceState state)
        {
            Updates.Add(state);
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    private sealed class TestPreferences(AppPreferences? preferences = null) : IPreferencesService
    {
        private readonly AppPreferences _preferences = preferences ?? new AppPreferences();

        public event EventHandler<AppPreferences>? PreferencesChanged
        {
            add { }
            remove { }
        }

        public AppPreferences GetPreferences()
        {
            return _preferences;
        }

        public void SavePreferences(AppPreferences preferences)
        {
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private ManualTimer? _timer;
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow()
        {
            return _utcNow;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new ManualTimer(callback, state, dueTime);
            return _timer;
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
            _timer?.Advance(delta);
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private bool _disposed;
        private TimeSpan _remaining = dueTime;

        public bool Change(TimeSpan newDueTime, TimeSpan period)
        {
            _remaining = newDueTime;
            return !_disposed;
        }

        public void Dispose()
        {
            _disposed = true;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Advance(TimeSpan delta)
        {
            if (_disposed)
                return;
            if (delta < _remaining)
            {
                _remaining -= delta;
                return;
            }

            _disposed = true;
            callback(state);
        }
    }
}