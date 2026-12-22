using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class YouTubePlaybackTelemetryTests
{
    [Fact]
    public void DependencyInjectionResolvesTelemetryServiceWithClientProvider()
    {
        var services = new ServiceCollection();
        services.AddSilverScreenServices(new ApplicationConfiguration());

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        var telemetry = provider.GetRequiredService<IYouTubePlaybackTelemetryService>();
        Assert.IsType<YouTubePlaybackTelemetryService>(telemetry);
        Assert.IsType<WatchHistoryPauseState>(provider.GetRequiredService<IWatchHistoryPauseState>());
    }

    [Fact]
    public async Task WatchHistoryPauseStopsAndResumesReportingWithoutChangingPreferences()
    {
        const string videoId = "vid1_123456";
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        var clock = new Clock();
        var preferences = new Preferences();
        var pauseState = new WatchHistoryPauseState();
        pauseState.SetPaused(true);

        using var service = new YouTubePlaybackTelemetryService(preferences, new Session(), clock,
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer)),
            pauseState);
        using var telemetry = service.Start(new PlaybackRequest([Video(videoId)]));

        telemetry.UpdateState(State(0, 1));
        await Task.Delay(50);
        Assert.False(reports.Reader.TryRead(out _));
        Assert.True(preferences.GetPreferences().YouTubePlaybackTelemetryEnabled);

        pauseState.SetPaused(false);
        telemetry.UpdateState(State(0, 2));
        var report = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(videoId, report.Id);
        Assert.Equal(TimeSpan.FromSeconds(2), report.State.Position);
    }

    [Fact]
    public async Task PausingDuringDisposeDrainCancelsWithoutFinalProgress()
    {
        const string videoId = "vid1_123456";
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        var release = NewSignal();
        var cancellationObserved = NewSignal();
        var pauseState = new WatchHistoryPauseState();
        using var service = new YouTubePlaybackTelemetryService(new Preferences(), new Session(), new Clock(),
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer, afterReport: (_, token) =>
                {
                    token.Register(() => cancellationObserved.TrySetResult());
                    return release.Task.WaitAsync(token);
                })),
            pauseState);
        var telemetry = service.Start(new PlaybackRequest([Video(videoId)]));

        try
        {
            telemetry.UpdateState(State(0, 0));
            Assert.Equal(TimeSpan.Zero, (await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)))
                .State.Position);
            telemetry.UpdateState(State(0, 7));
            telemetry.Dispose();
            pauseState.SetPaused(true);

            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            release.SetResult();
            Assert.False(reports.Reader.TryRead(out _));
        }
        finally
        {
            release.TrySetResult();
            telemetry.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowStartDoesNotReportOldProgressAfterChangingVideos(bool replaceAtSameIndex)
    {
        const string firstId = "vid1_123456";
        const string secondId = "vid2_123456";
        var started = NewSignal();
        var canceled = NewSignal();
        var release = NewSignal();
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        using var service = new YouTubePlaybackTelemetryService(new Preferences(), new Session(), new Clock(),
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer, id.ToString() == firstId
                    ? async token =>
                    {
                        started.SetResult();
                        await using var registration = token.Register(canceled.SetResult);
                        await release.Task;
                    }
                    : null)));
        using var telemetry = service.Start(new PlaybackRequest([Video(firstId), Video(secondId)]));

        telemetry.UpdateState(State(0, 1));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        telemetry.UpdateState(State(0, 12));
        if (replaceAtSameIndex)
            telemetry.UpdateQueue(new PlaybackRequest([Video(secondId)]), 0);
        telemetry.UpdateState(State(replaceAtSameIndex ? 0 : 1, 3));

        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var report = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(secondId, report.Id);
        Assert.Equal(TimeSpan.FromSeconds(3), report.State.Position);
        Assert.False(reports.Reader.TryRead(out _));
        release.SetResult();
    }


    [Fact]
    public async Task FailedStartDoesNotReportPauseAndRetriesPlayingAfterCadence()
    {
        const string videoId = "vid1_123456";
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        var clock = new Clock();
        var startAttempted = NewSignal();
        var release = NewSignal();
        var retryStarted = NewSignal();
        var attempts = 0;
        using var service = new YouTubePlaybackTelemetryService(new Preferences(), new Session(), clock,
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer, async token =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        startAttempted.SetResult();
                        await release.Task.WaitAsync(token);
                        throw new InvalidOperationException("start failed");
                    }

                    retryStarted.SetResult();
                })));
        using var telemetry = service.Start(new PlaybackRequest([Video(videoId)]));

        telemetry.UpdateState(State(0, 1));
        await startAttempted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        telemetry.UpdateState(State(0, 2) with { IsPaused = true });
        clock.Advance(TimeSpan.FromSeconds(15));
        release.SetResult();
        telemetry.UpdateState(State(0, 3));

        await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var report = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(report.State.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(3), report.State.Position);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ProgressCadenceStartsAtDispatchAfterSlowStart()
    {
        const string videoId = "vid1_123456";
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        var clock = new Clock();
        var startEntered = NewSignal();
        var releaseStart = NewSignal();
        using var service = new YouTubePlaybackTelemetryService(new Preferences(), new Session(), clock,
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer, async token =>
                {
                    startEntered.TrySetResult();
                    await releaseStart.Task.WaitAsync(token);
                })));
        using var telemetry = service.Start(new PlaybackRequest([Video(videoId)]));

        telemetry.UpdateState(State(0, 0));
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromMinutes(1));
        releaseStart.SetResult();
        Assert.Equal(TimeSpan.Zero, (await NextReport()).State.Position);

        clock.Advance(TimeSpan.FromSeconds(14));
        var cadenceEvaluation = clock.ArmNextRead();
        telemetry.UpdateState(State(0, 1));
        await cadenceEvaluation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(reports.Reader.TryRead(out _));

        clock.Advance(TimeSpan.FromSeconds(1));
        telemetry.UpdateState(State(0, 2));
        Assert.Equal(TimeSpan.FromSeconds(2), (await NextReport()).State.Position);

        return;

        Task<(string Id, PlaybackPresenceState State)> NextReport()
        {
            return reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }


    [Fact]
    public async Task SlowReportCoalescesUpdatesAndPlayingProgressRespectsTheCadence()
    {
        const string videoId = "vid1_123456";
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        var clock = new Clock();
        var releaseFirst = NewSignal();
        var releaseSecond = NewSignal();
        using var service = new YouTubePlaybackTelemetryService(new Preferences(), new Session(), clock,
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer, afterReport: (state, token) =>
                    state.Position == TimeSpan.Zero
                        ? releaseFirst.Task.WaitAsync(token)
                        : state.Position == TimeSpan.FromSeconds(16)
                            ? releaseSecond.Task.WaitAsync(token)
                            : Task.CompletedTask)));
        using var telemetry = service.Start(new PlaybackRequest([Video(videoId)]));

        try
        {
            telemetry.UpdateState(State(0, 0));
            Assert.Equal(TimeSpan.Zero, (await NextReport()).State.Position);
            for (var i = 1; i <= 14; i++)
                telemetry.UpdateState(State(0, i));
            clock.Advance(TimeSpan.FromSeconds(15));
            telemetry.UpdateState(State(0, 15));
            telemetry.UpdateState(State(0, 16));
            releaseFirst.SetResult();
            Assert.Equal(TimeSpan.FromSeconds(16), (await NextReport()).State.Position);

            clock.Advance(TimeSpan.FromSeconds(14));
            var cadenceEvaluation = clock.ArmNextRead();
            telemetry.UpdateState(State(0, 29));
            releaseSecond.SetResult();
            await cadenceEvaluation.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(reports.Reader.TryRead(out _));

            telemetry.UpdateState(State(0, 30) with { IsPaused = true });
            var paused = (await NextReport()).State;
            Assert.True(paused.IsPaused);
            Assert.Equal(TimeSpan.FromSeconds(30), paused.Position);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
        }

        return;

        Task<(string Id, PlaybackPresenceState State)> NextReport()
        {
            return reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DisposeFlushesLatestCoalescedProgressAfterBlockedReport()
    {
        const string videoId = "vid1_123456";
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        var release = NewSignal();
        using var service = new YouTubePlaybackTelemetryService(new Preferences(), new Session(), new Clock(),
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer, afterReport: (_, token) => release.Task.WaitAsync(token))));
        var telemetry = service.Start(new PlaybackRequest([Video(videoId)]));

        telemetry.UpdateState(State(0, 0));
        Assert.Equal(TimeSpan.Zero, (await NextReport()).State.Position);
        telemetry.UpdateState(State(0, 7));
        telemetry.UpdateState(State(0, 9));
        telemetry.Dispose();
        release.SetResult();

        Assert.Equal(TimeSpan.FromSeconds(9), (await NextReport()).State.Position);
        Assert.False(reports.Reader.TryRead(out _));

        return;

        Task<(string Id, PlaybackPresenceState State)> NextReport()
        {
            return reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationDuringDisposeDrainCancelsWithoutFinalProgress(bool revokeConsent)
    {
        const string videoId = "vid1_123456";
        var reports = Channel.CreateUnbounded<(string Id, PlaybackPresenceState State)>();
        var release = NewSignal();
        var cancellationObserved = NewSignal();
        var preferences = new Preferences();
        var session = new Session();
        using var service = new YouTubePlaybackTelemetryService(preferences, session, new Clock(),
            (id, _) => Task.FromResult<YouTubePlaybackTelemetryService.IPlaybackReporter>(
                new Reporter(id.ToString(), reports.Writer, afterReport: (_, token) =>
                {
                    token.Register(() => cancellationObserved.TrySetResult());
                    return release.Task.WaitAsync(token);
                })));
        var telemetry = service.Start(new PlaybackRequest([Video(videoId)]));

        try
        {
            telemetry.UpdateState(State(0, 0));
            Assert.Equal(TimeSpan.Zero, (await NextReport()).State.Position);
            telemetry.UpdateState(State(0, 7));
            telemetry.UpdateState(State(0, 9));
            telemetry.Dispose();
            if (revokeConsent)
                preferences.SavePreferences(new AppPreferences { YouTubePlaybackTelemetryEnabled = false });
            else
                session.ClearSession();

            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            release.SetResult();
            Assert.False(reports.Reader.TryRead(out _));
        }
        finally
        {
            release.TrySetResult();
            telemetry.Dispose();
        }

        return;

        Task<(string Id, PlaybackPresenceState State)> NextReport()
        {
            return reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    private static VideoSummary Video(string id)
    {
        return new VideoSummary(id, id, "Channel", TimeSpan.FromMinutes(3), "", false);
    }

    private static PlaybackPresenceState State(int index, int position)
    {
        return new PlaybackPresenceState(index, TimeSpan.FromSeconds(position), TimeSpan.FromMinutes(3), false, 1,
            DateTimeOffset.UnixEpoch);
    }

    private static TaskCompletionSource NewSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Clock : TimeProvider
    {
        private TaskCompletionSource? _nextRead;
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref _nextRead, null)?.TrySetResult();
            return Interlocked.Read(ref _timestamp);
        }

        public Task ArmNextRead()
        {
            var signal = NewSignal();
            Interlocked.Exchange(ref _nextRead, signal);
            return signal.Task;
        }

        public void Advance(TimeSpan time)
        {
            Interlocked.Add(ref _timestamp, time.Ticks);
        }
    }

    private sealed class Reporter(
        string id,
        ChannelWriter<(string Id, PlaybackPresenceState State)> reports,
        Func<CancellationToken, Task>? start = null,
        Func<PlaybackPresenceState, CancellationToken, Task>? afterReport = null)
        : YouTubePlaybackTelemetryService.IPlaybackReporter
    {
        public Task StartAsync(CancellationToken token)
        {
            return start?.Invoke(token) ?? Task.CompletedTask;
        }

        public async Task ReportAsync(PlaybackPresenceState state, CancellationToken token)
        {
            await reports.WriteAsync((id, state), token);
            if (afterReport is not null)
                await afterReport(state, token);
        }
    }

    private sealed class Preferences : IPreferencesService
    {
        private AppPreferences _current = new() { YouTubePlaybackTelemetryEnabled = true };
        public event EventHandler<AppPreferences>? PreferencesChanged;

        public AppPreferences GetPreferences()
        {
            return _current;
        }

        public void SavePreferences(AppPreferences preferences)
        {
            _current = preferences;
            PreferencesChanged?.Invoke(this, preferences);
        }
    }

    private sealed class Session : ISessionService
    {
        public event EventHandler? SessionChanged;

        public AccountSession GetCurrentSession()
        {
            return AccountSession.SignedOut;
        }

        public ManualSessionCookies? GetManualSessionCookies()
        {
            return null;
        }

        public void SetManualSession(string cookieContent, SessionCookieFormat format)
        {
            throw new NotSupportedException();
        }

        public void ClearSession()
        {
            SessionChanged?.Invoke(this, EventArgs.Empty);
        }

        public CookieFileLease? AcquireCookieFileLease()
        {
            return null;
        }

        public CookieContainer? CreateCookieContainer()
        {
            return null;
        }
    }
}