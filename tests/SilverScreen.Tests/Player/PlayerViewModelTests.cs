using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Infrastructure.Queue;

namespace SilverScreen.Tests.Player;

public sealed class PlayerViewModelTests : IDisposable
{
    private readonly TrackingCoordinator _coordinator = new();
    private readonly FakeEngagement _engagement = new();
    private readonly FakeMpvEngine _engine = new();
    private readonly FakeMediaResolver _mediaResolver = new();
    private readonly FakePlaybackProgress _playbackProgress = new();
    private readonly FakePreferences _preferences = new();
    private readonly QueueService _queue = new();
    private readonly FakeRating _rating = new();
    private readonly FakeSession _session = new(new AccountSession(true, "Test User", "https://avatar", true));
    private readonly FakeSponsorBlock _sponsorBlock = new();
    private readonly PlayerViewModel _vm;

    public PlayerViewModelTests()
    {
        var deps = new PlayerDependencies(
            _preferences,
            _coordinator.Coordinator,
            _playbackProgress,
            _engagement,
            _rating,
            _sponsorBlock,
            _session,
            new StubCommentService(),
            _mediaResolver,
            _queue,
            new StubThumbnailService());

        var loader = new PlaybackSourceLoader(_mediaResolver, TimeSpan.Zero);
        _vm = new PlayerViewModel(_engine, loader, deps, static a => a());
        _vm.NotifyRendererReady();
    }

    public void Dispose()
    {
        _vm.Dispose();
        _coordinator.Dispose();
    }

    [Fact]
    public async Task PresentAsync_StartsPlaybackWithoutModifyingQueue()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "First");
        var v2 = CreateVideo("abc123_X-yZ", "Second");

        var status = await _vm.PresentAsync(new PlaybackRequest([v1, v2], 1));

        Assert.Equal("Opening embedded player.", status);
        Assert.Equal(v2, _vm.CurrentVideo);
        Assert.Equal(1, _vm.CurrentPlaylistIndex);
        Assert.Empty(_queue.Items);
        Assert.True(_vm.Queue.HasMultiple);
        Assert.False(_vm.Queue.IsQueuePlayback);
        Assert.Equal(-1, _vm.Queue.CurrentIndex);
        Assert.True(_vm.Queue.CanGoPrevious);
        Assert.False(_vm.Queue.CanGoNext);
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _vm.EndSession();
        Assert.Null(_vm.CurrentVideo);
    }

    [Fact]
    public async Task PresentAsync_StandaloneVideo_PreservesExistingWatchQueue()
    {
        var q1 = CreateVideo("dQw4w9WgXcQ", "Queued 1");
        var q2 = CreateVideo("abc123_X-yZ", "Queued 2");
        var q3 = CreateVideo("M7lc1UVf-VE", "Queued 3");
        var standalone = CreateVideo("9bZkp7q19f0", "Standalone");
        _queue.Add(q1);
        _queue.Add(q2);
        _queue.Add(q3);

        var status = await _vm.PresentAsync(new PlaybackRequest([standalone]));

        Assert.Equal("Opening embedded player.", status);
        Assert.Equal(standalone, _vm.CurrentVideo);
        Assert.Equal([q1.Id, q2.Id, q3.Id], _queue.Items.Select(static i => i.Video.Id));
        Assert.False(_vm.Queue.IsQueuePlayback);
        Assert.Equal(-1, _vm.Queue.CurrentIndex);
        Assert.Equal(3, _vm.Queue.QueueItemCount);
        Assert.True(_vm.Queue.HasQueueItems);
        Assert.False(_vm.Queue.HasMultiple);
        Assert.False(_vm.Queue.CanGoPrevious);
        Assert.False(_vm.Queue.CanGoNext);
    }

    [Fact]
    public async Task ExternalQueueMutation_DuringStandalonePlayback_DoesNotInterruptPlayback()
    {
        var q1 = CreateVideo("dQw4w9WgXcQ", "Queued 1");
        var q2 = CreateVideo("abc123_X-yZ", "Queued 2");
        var q3 = CreateVideo("M7lc1UVf-VE", "Queued 3");
        var standalone = CreateVideo("9bZkp7q19f0", "Standalone");
        _queue.Add(q1);
        _queue.Add(q2);

        await _vm.PresentAsync(new PlaybackRequest([standalone]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _queue.Add(q3);
        Assert.Equal(standalone, _vm.CurrentVideo);
        Assert.Equal(3, _vm.Queue.QueueItemCount);

        _queue.Replace([q3, q1]);
        Assert.Equal(standalone, _vm.CurrentVideo);
        Assert.Equal(2, _vm.Queue.QueueItemCount);

        _queue.Clear();
        Assert.Equal(standalone, _vm.CurrentVideo);
        Assert.Equal(0, _vm.Queue.QueueItemCount);
        Assert.False(_vm.Queue.HasQueueItems);
        Assert.Equal(0, _engine.StopCalls);
        Assert.Single(_engine.LoadedSources);
    }

    [Fact]
    public async Task PlayQueueIndex_DuringStandalonePlayback_StartsQueuePlaybackAtRequestedIndex()
    {
        var q1 = CreateVideo("dQw4w9WgXcQ", "Queued 1");
        var q2 = CreateVideo("abc123_X-yZ", "Queued 2");
        var q3 = CreateVideo("M7lc1UVf-VE", "Queued 3");
        var standalone = CreateVideo("9bZkp7q19f0", "Standalone");
        _queue.Add(q1);
        _queue.Add(q2);
        _queue.Add(q3);

        await _vm.PresentAsync(new PlaybackRequest([standalone]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _vm.PlayQueueIndex(1);
        Assert.Equal(q2, _vm.CurrentVideo);
        Assert.Equal(1, _vm.CurrentPlaylistIndex);
        Assert.True(_vm.Queue.IsQueuePlayback);
        Assert.Equal(1, _vm.Queue.CurrentIndex);
        Assert.True(_vm.Queue.CanGoPrevious);
        Assert.True(_vm.Queue.CanGoNext);
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task PresentAsync_QueuePlayAllWhenSameVideoIsPlayingStandalone_SwitchesToQueuePlayback()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "First");
        var v2 = CreateVideo("abc123_X-yZ", "Second");
        _queue.Add(v1);
        _queue.Add(v2);

        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.False(_vm.Queue.IsQueuePlayback);
        Assert.False(_vm.Queue.CanGoNext);

        await _vm.PresentAsync(new PlaybackRequest([v1, v2], IsQueuePlayback: true));
        Assert.True(_vm.Queue.IsQueuePlayback);
        Assert.Equal(0, _vm.Queue.CurrentIndex);
        Assert.Equal(2, _vm.Queue.Count);
        Assert.True(_vm.Queue.CanGoNext);
    }

    [Fact]
    public async Task PresentAsync_BeforeRendererReady_ResolvesEarlyAndDefersEngineLoadUntilNotified()
    {
        _vm.NotifyRendererUnrealized();
        var v1 = CreateVideo("dQw4w9WgXcQ", "Deferred");

        await _vm.PresentAsync(new PlaybackRequest([v1]));
        // Resolution begins immediately in parallel with renderer startup, while engine.Load stays deferred.
        Assert.True(SpinWait.SpinUntil(() => _mediaResolver.ResolveCalls.Count == 1, TimeSpan.FromSeconds(2)));
        Assert.Empty(_engine.LoadedSources);
        Assert.True(_vm.Loading.IsLoading);

        _vm.NotifyRendererReady();
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));
        // NotifyRendererReady must reuse the already-resolved source instead of re-fetching.
        Assert.Single(_mediaResolver.ResolveCalls);
    }

    [Fact]
    public async Task IsSameVideoPlaying_MatchesActiveVideoAndClearsOnFailure()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "First");
        var v2 = CreateVideo("abc123_X-yZ", "Second");

        Assert.False(_vm.IsSameVideoPlaying(new PlaybackRequest([v1])));
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(_vm.IsSameVideoPlaying(new PlaybackRequest([v1])));
        Assert.True(_vm.IsSameVideoPlaying(new PlaybackRequest([v1, v2])));
        Assert.False(_vm.IsSameVideoPlaying(new PlaybackRequest([v2])));

        _engine.RaiseEngineError("Network failure");
        Assert.False(_vm.IsSameVideoPlaying(new PlaybackRequest([v1])));
        Assert.NotNull(_vm.Error);
    }

    [Fact]
    public async Task ExternalQueueMutation_ReorderRemoveAndEmpty_StaysCoherent()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "First");
        var v2 = CreateVideo("abc123_X-yZ", "Second");
        var v3 = CreateVideo("M7lc1UVf-VE", "Third");
        _queue.Replace([v1, v2]);

        await _vm.PresentAsync(new PlaybackRequest([v1, v2], IsQueuePlayback: true));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        // Reorder so v1 moves to index 1
        _queue.Replace([v2, v1, v3]);
        Assert.Equal("dQw4w9WgXcQ", _vm.CurrentVideo?.Id);
        Assert.Equal(1, _vm.CurrentPlaylistIndex);
        Assert.Single(_engine.LoadedSources); // Did not restart current item

        // Remove current item -> switches to remaining item
        _queue.Replace([v2, v3]);
        Assert.Equal("M7lc1UVf-VE", _vm.CurrentVideo?.Id);
        Assert.Equal(1, _vm.CurrentPlaylistIndex);
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));

        // Clearing queue ends session
        _queue.Clear();
        Assert.Null(_vm.CurrentVideo);
        Assert.Equal(1, _engine.StopCalls);
    }

    [Fact]
    public async Task Eof_AutoAdvancesToNextVideoWhenEnabled()
    {
        _preferences.Current = _preferences.Current with { AutoAdvanceNextVideo = true };
        var v1 = CreateVideo("dQw4w9WgXcQ", "First");
        var v2 = CreateVideo("abc123_X-yZ", "Second");

        await _vm.PresentAsync(new PlaybackRequest([v1, v2]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));
        Assert.False(_engine.LoadedSources[0].KeepOpen);

        _engine.RaiseMediaEnded(new MpvMediaEndedEventArgs(MpvEndReason.Eof, null, null));

        Assert.Equal("abc123_X-yZ", _vm.CurrentVideo?.Id);
        Assert.Equal(1, _vm.CurrentPlaylistIndex);
        Assert.False(_vm.IsEnded);
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));
        Assert.True(_engine.LoadedSources[1].KeepOpen); // Last video stays open
    }

    [Fact]
    public async Task EofReached_SetsIsEndedRevealsChromeAndRestartSeeksToStartAndUnpauses()
    {
        var chromeActivityCount = 0;
        _vm.ChromeActivityRequested += () => chromeActivityCount++;

        var v1 = CreateVideo("dQw4w9WgXcQ", "Ending");
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _engine.EmitState(PlayingState(179, 180));
        Assert.True(_vm.IsPlaying);
        Assert.False(_vm.IsEnded);
        var activityBeforeEof = chromeActivityCount;

        _engine.EmitState(PlayingState(180, 180) with { IsPaused = true, IsEofReached = true });
        Assert.True(_vm.IsEnded);
        Assert.False(_vm.IsPlaying);
        Assert.Equal(activityBeforeEof + 1, chromeActivityCount);

        // TogglePause when ended restarts from 0 and unpauses
        _vm.TogglePause();
        Assert.False(_vm.IsEnded);
        Assert.False(_vm.IsPaused);
        Assert.True(_vm.IsPlaying);
        Assert.Contains(0.0, _engine.AbsoluteSeeks);
        Assert.Equal(false, _engine.LastSetPaused);
        Assert.Equal(0, _engine.TogglePauseCalls);
    }

    [Fact]
    public async Task EofReached_ClearsWhenSeekingBackBeforeEnd()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "RewindFromEnd");
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _engine.EmitState(PlayingState(180, 180) with { IsPaused = true, IsEofReached = true });
        Assert.True(_vm.IsEnded);

        _engine.EmitState(PlayingState(170, 180) with { IsPaused = true, IsEofReached = false });
        Assert.False(_vm.IsEnded);
        Assert.False(_vm.IsPlaying);
    }

    [Fact]
    public async Task MediaEndedEof_WithoutAutoAdvance_SetsIsEndedAndReloadsOnRestartWhenUnloaded()
    {
        _preferences.Current = _preferences.Current with { AutoAdvanceNextVideo = false };
        var v1 = CreateVideo("dQw4w9WgXcQ", "Single");
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _engine.RaiseMediaEnded(new MpvMediaEndedEventArgs(MpvEndReason.Eof, null, null));
        Assert.True(_vm.IsEnded);
        Assert.True(_vm.IsPaused);
        Assert.False(_vm.IsPlaying);

        // When HasMedia is false, Restart reloads the current item
        _vm.TogglePause();
        Assert.False(_vm.IsEnded);
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task MediaError403OnFastStartup_AutomaticallyRecoversWithStockStream()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "Fast");
        _mediaResolver.SetMedia(v1.Id, new ResolvedMedia(
            "https://cdn.example.com/fast.webm", null, "Best", DateTimeOffset.UtcNow.AddHours(6), null)
        {
            UsedExperimentalFastStartup = true
        });
        _mediaResolver.StockMedia = new ResolvedMedia(
            "https://cdn.example.com/stock.webm", null, "Best", DateTimeOffset.UtcNow.AddHours(6), null);

        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _engine.RaiseMediaEnded(new MpvMediaEndedEventArgs(MpvEndReason.Error, "HTTP error 403 Forbidden", 403));

        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));
        Assert.Equal("https://cdn.example.com/stock.webm", _engine.LoadedSources[1].VideoUri);
        Assert.Null(_vm.Error);
    }

    [Fact]
    public async Task Resume_AutoResumeSeeksAndShowsRestartPrompt()
    {
        _preferences.Current = _preferences.Current with
        {
            ResumePlaybackAutomatically = true,
            ResumePlaybackOnDemand = false
        };
        var v1 = CreateVideo("dQw4w9WgXcQ", "ResumeTest");
        _playbackProgress.Progress[v1.Id] = new YouTubePlaybackProgress(null, TimeSpan.FromSeconds(60), false);

        await _vm.PresentAsync(new PlaybackRequest([v1]));
        _engine.EmitState(PlayingState(1, 120));

        Assert.Contains(60.0, _engine.AbsoluteSeeks);
        Assert.Equal(ResumePromptMode.Restart, _vm.Prompt.ResumeMode);

        Assert.True(_vm.TryRestart());
        Assert.Contains(0.0, _engine.AbsoluteSeeks);
        Assert.Equal(ResumePromptMode.None, _vm.Prompt.ResumeMode);
    }

    [Fact]
    public async Task SponsorBlock_AutoSkipSeeksAndEmitsCategoryOsd()
    {
        _preferences.Current = _preferences.Current with
        {
            SponsorBlockAutoSkipEnabled = true,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        };
        var v1 = CreateVideo("dQw4w9WgXcQ", "Sponsored");
        _sponsorBlock.Segments[v1.Id] =
        [
            new SponsorBlockSegment("seg-1", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(50),
                SponsorBlockCategories.Sponsor)
        ];

        var osdMessages = new List<OsdDisplayModel>();
        _vm.OsdRequested += osdMessages.Add;

        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _vm.SponsorBlockSegments.Count == 1, TimeSpan.FromSeconds(2)));

        _engine.EmitState(PlayingState(32, 180));

        Assert.Contains(50.0, _engine.AbsoluteSeeks);
        Assert.Contains(osdMessages, m => m is { SecondaryText: "Skipped", Text: "Sponsor" });
    }

    [Fact]
    public async Task ToggleMute_UpdatesAudioStateAndEmitsOsd()
    {
        var osd = new List<OsdDisplayModel>();
        _vm.OsdRequested += osd.Add;

        var v1 = CreateVideo("dQw4w9WgXcQ", "AudioTest");
        await _vm.PresentAsync(new PlaybackRequest([v1]));

        _vm.ToggleMute();

        Assert.True(_vm.Audio.IsMuted);
        Assert.Equal(1, _engine.ToggleMuteCalls);
        Assert.Contains(osd,
            m => m is { Text: "0%", IsDimmed: true, LevelFraction: 0.0, IconName: "audio-volume-muted-symbolic" });
    }

    [Fact]
    public async Task SeekToFraction_SeeksToExpectedPercentageAndEmitsTimestampOsd()
    {
        var osd = new List<OsdDisplayModel>();
        _vm.OsdRequested += osd.Add;

        var v1 = CreateVideo("dQw4w9WgXcQ", "JumpTest");
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        _engine.EmitState(PlayingState(10, 200));

        _vm.SeekToFraction(0.5);

        Assert.Contains(100.0, _engine.AbsoluteSeeks);
        Assert.Contains(osd, m => m.Text == "1:40");
    }

    [Fact]
    public async Task VideoDetails_FetchedOnce_PopulatesDetailsEngagementAndChapters()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "");
        _mediaResolver.VideoDetails[v1.Id] = new YouTubeVideoDetails(
            "0:00 Intro\n1:00 Main Part", 10_000, DateTimeOffset.UtcNow,
            "Enriched Title", "Channel", 1234, ChannelUrl: "https://youtube.com/@chan");

        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _vm.VideoDetails.Details is not null, TimeSpan.FromSeconds(2)));

        Assert.Equal("Enriched Title", _vm.CurrentVideo?.Title);
        Assert.Equal(1234, _vm.Engagement.Engagement?.Likes);
        Assert.Equal(2, _vm.EffectiveChapters.Count);
        Assert.Equal("Intro", _vm.EffectiveChapters[0].Title);
        Assert.Equal("Main Part", _vm.EffectiveChapters[1].Title);
    }

    [Fact]
    public async Task SelectQuality_ReloadsPreservingPositionVolumeAndSpeed()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "Quality");
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _engine.EmitState(new MpvState(
            TimeSpan.FromSeconds(85), TimeSpan.FromMinutes(3),
            true, false, 72, 1.5,
            true, true, false,
            false, 0, false,
            [new MpvSubtitleTrack(1, "en", "English", true)],
            []));

        _vm.SelectQuality(new QualityOption("720p", "720p", false));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));

        var reload = _engine.LoadedSources[1];
        Assert.Equal(TimeSpan.FromSeconds(85), reload.StartPosition);
        Assert.True(reload.StartPaused);
        Assert.Equal(72, reload.RestoreVolume);
        Assert.Equal(1.5, reload.RestoreSpeed);
    }

    [Fact]
    public async Task Retry_ReloadsAfterFailureWithoutLosingLastRequest()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "RetryTest");
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        _engine.RaiseEngineError("Transient network drop");
        Assert.NotNull(_vm.Error);

        _vm.Retry();
        Assert.Null(_vm.Error);
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task TogglePreferredSubtitle_SelectsPreferredTrackAndPersistsPreference()
    {
        _preferences.Current = _preferences.Current with { PreferredSubtitleLanguage = "fr", SubtitlesEnabled = false };
        var osd = new List<OsdDisplayModel>();
        _vm.OsdRequested += osd.Add;

        var v1 = CreateVideo("dQw4w9WgXcQ", "Subs");
        await _vm.PresentAsync(new PlaybackRequest([v1]));
        _engine.EmitState(PlayingState(5, 120) with
        {
            SubtitleTracks =
            [
                new MpvSubtitleTrack(1, "en", "English", false),
                new MpvSubtitleTrack(2, "fr", "French", false)
            ]
        });

        _vm.TogglePreferredSubtitle();
        Assert.True(_vm.SubtitleTracks[1].IsSelected);
        Assert.True(_preferences.Current.SubtitlesEnabled);
        Assert.Contains(osd, m => m.Text == "French");

        _vm.TogglePreferredSubtitle();
        Assert.All(_vm.SubtitleTracks, t => Assert.False(t.IsSelected));
        Assert.False(_preferences.Current.SubtitlesEnabled);
        Assert.Contains(osd, m => m.Text == "Off");
    }

    [Fact]
    public async Task SubmitVoteAsync_TogglesLikeAndUpdatesState()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "Vote");
        await _vm.PresentAsync(new PlaybackRequest([v1]));

        Assert.True(await _vm.SubmitVoteAsync(VideoVote.Like));
        Assert.Equal(YouTubeRatingState.Like, _vm.Engagement.RatingState);

        Assert.True(await _vm.SubmitVoteAsync(VideoVote.Like));
        Assert.Equal(YouTubeRatingState.None, _vm.Engagement.RatingState);
    }

    [Fact]
    public async Task ReplayHeatmap_LoadsFromDetailsAndClearsOnVideoSwitch()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "First");
        var v2 = CreateVideo("abc123_X-yZ", "Second");
        var heatmap = new[]
        {
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(60), 0.2),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), 1.0)
        };
        _mediaResolver.VideoDetails[v1.Id] = new YouTubeVideoDetails(
            "Desc", 100, DateTimeOffset.UtcNow, v1.Title, v1.ChannelName, ReplayHeatmap: heatmap);

        await _vm.PresentAsync(new PlaybackRequest([v1, v2]));
        Assert.Equal(2, _vm.ReplayHeatmap.Count);

        _vm.NextVideo();
        Assert.Empty(_vm.ReplayHeatmap);
    }

    [Fact]
    public async Task SelectAudioTrack_UpdatesSelectionAndPreservesTrackAcrossQualitySwitch()
    {
        await _vm.PresentAsync(new PlaybackRequest([CreateVideo("dQw4w9WgXcQ", "Audio Test")]));
        _vm.NotifyRendererReady();
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 1, TimeSpan.FromSeconds(2)));

        var audioTracks = new MpvAudioTrack[]
        {
            new(-1, "en.3", "en", "English", false, false, true),
            new(1, "ja.4", "ja", "Japanese original", true, true, false)
        };
        _engine.EmitState(PlayingState(30, 120) with { AudioTracks = audioTracks });

        Assert.Equal(2, _vm.AudioTracks.Count);
        Assert.True(_vm.AudioTracks[1].IsSelected);

        _vm.SelectAudioTrack(-1);
        Assert.Equal([-1L], _engine.SelectedAudioTrackIds);
        Assert.True(_vm.AudioTracks[0].IsSelected);
        Assert.False(_vm.AudioTracks[1].IsSelected);

        _vm.SelectQuality(new QualityOption("720p", "720p", false));
        Assert.True(SpinWait.SpinUntil(() => _engine.LoadedSources.Count == 2, TimeSpan.FromSeconds(2)));

        var lastCall = _mediaResolver.ResolveCalls.Last();
        Assert.Equal("720p", lastCall.Quality);
        Assert.Equal("en.3", lastCall.PreferredAudioTrack);
    }

    private static VideoSummary CreateVideo(string id, string title)
    {
        return new VideoSummary(id, title, "Channel", TimeSpan.FromMinutes(3), "https://img.example.com/t.jpg", false);
    }

    private static MpvState PlayingState(double positionSeconds, double durationSeconds)
    {
        return new MpvState(TimeSpan.FromSeconds(positionSeconds), TimeSpan.FromSeconds(durationSeconds),
            false, false, 100, 1, true, true, false, false, 0, false, [], []);
    }

    private sealed class FakeMpvEngine : IMpvEngine
    {
        public List<MpvMediaSource> LoadedSources { get; } = [];
        public List<double> AbsoluteSeeks { get; } = [];
        public List<long> SelectedAudioTrackIds { get; } = [];
        public int StopCalls { get; private set; }
        public int ToggleMuteCalls { get; private set; }
        public int TogglePauseCalls { get; private set; }
        public bool? LastSetPaused { get; private set; }
        public bool IsAvailable => true;
        public string? AvailabilityError => null;
        public MpvState State { get; private set; } = MpvState.Idle;

        public event EventHandler? RenderRequested;
        public event EventHandler<MpvState>? StateChanged;
        public event EventHandler<MpvMediaEndedEventArgs>? MediaEnded;
        public event EventHandler<string>? EngineError;
        public event EventHandler<TimeSpan>? StreamDelayDetected;

        public void InitializeRenderer()
        {
        }

        public long? GetNextFrameDelayMicroseconds()
        {
            return null;
        }

        public void Render(int width, int height)
        {
        }

        public void ShutdownRenderer()
        {
        }

        public void Load(MpvMediaSource source)
        {
            LoadedSources.Add(source);
        }

        public void Stop()
        {
            StopCalls++;
        }

        public void SetPaused(bool paused)
        {
            LastSetPaused = paused;
        }

        public void TogglePause()
        {
            TogglePauseCalls++;
        }

        public void SeekRelative(double seconds)
        {
        }

        public void SeekAbsolute(double seconds, bool exact = true)
        {
            AbsoluteSeeks.Add(seconds);
        }

        public void StepFrame(bool forward)
        {
        }

        public void SetVolume(double volume)
        {
        }

        public void AdjustVolume(double delta)
        {
        }

        public void ToggleMute()
        {
            ToggleMuteCalls++;
        }

        public void SetSpeed(double speed)
        {
        }

        public void SelectSubtitleTrack(long trackId)
        {
        }

        public void SelectAudioTrack(long trackId)
        {
            SelectedAudioTrackIds.Add(trackId);
        }

        public void SetKeepOpen(bool keepOpen)
        {
        }

        public PlaybackStats? GetPlaybackStats(bool includeTracks = false, string? fallbackTitle = null)
        {
            return null;
        }

        public void Dispose()
        {
        }

        public void EmitState(MpvState state)
        {
            State = state;
            StateChanged?.Invoke(this, state);
        }

        public void RaiseMediaEnded(MpvMediaEndedEventArgs args)
        {
            MediaEnded?.Invoke(this, args);
        }

        public void RaiseEngineError(string detail)
        {
            EngineError?.Invoke(this, detail);
        }
    }

    private sealed class FakePreferences : IPreferencesService
    {
        private AppPreferences _current = new();

        public AppPreferences Current
        {
            get => _current;
            set
            {
                _current = value;
                PreferencesChanged?.Invoke(this, value);
            }
        }

        public event EventHandler<AppPreferences>? PreferencesChanged;

        public AppPreferences GetPreferences()
        {
            return _current;
        }

        public void SavePreferences(AppPreferences preferences)
        {
            Current = preferences;
        }
    }

    private sealed class FakePlaybackProgress : IYouTubePlaybackProgressService
    {
        public Dictionary<string, YouTubePlaybackProgress> Progress { get; } = new(StringComparer.Ordinal);

        public Task<YouTubePlaybackProgress?> GetAsync(string videoId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Progress.GetValueOrDefault(videoId));
        }
    }

    private sealed class FakeSponsorBlock : ISponsorBlockService
    {
        public Dictionary<string, IReadOnlyList<SponsorBlockSegment>> Segments { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<SponsorBlockSegment>> GetSegmentsAsync(
            string videoId, IReadOnlyCollection<string> categories, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(
                Segments.TryGetValue(videoId, out var segs) ? segs : []);
        }
    }

    private sealed class FakeEngagement : IVideoEngagementService
    {
        public Task<VideoEngagement?> GetEngagementAsync(string videoId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<VideoEngagement?>(null);
        }
    }

    private sealed class FakeRating : IYouTubeRatingService
    {
        public Task<YouTubeRatingState> GetRatingStateAsync(string videoId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(YouTubeRatingState.None);
        }

        public Task<bool> SubmitVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }

        public Task<bool> RemoveVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSession(AccountSession session) : ISessionService
    {
        public event EventHandler? SessionChanged;

        public AccountSession GetCurrentSession()
        {
            return session;
        }

        public ManualSessionCookies? GetManualSessionCookies()
        {
            return null;
        }

        public void SetManualSession(string cookieContent, SessionCookieFormat format)
        {
        }

        public void ClearSession()
        {
        }

        public CookieFileLease? AcquireCookieFileLease()
        {
            return null;
        }
    }

    private sealed class StubCommentService : IYouTubeCommentService
    {
        public Task<YouTubeCommentsResult> LoadFirstPageAsync(
            string videoId, YouTubeCommentSort sort, int count = 20, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new YouTubeCommentsResult([], false, string.Empty));
        }

        public Task<YouTubeCommentsResult> LoadNextPageAsync(
            int count = 20, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new YouTubeCommentsResult([], false, string.Empty));
        }
    }

    private sealed class StubThumbnailService : IThumbnailService
    {
        public Task<ThumbnailResult?> GetThumbnailAsync(VideoSummary video,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<ThumbnailResult?>(null);
        }

        public Task<ThumbnailResult?> GetThumbnailAsync(string thumbnailUrl,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<ThumbnailResult?>(null);
        }
    }

    private sealed class FakeCookieProvider : ICookieFileProvider
    {
        public Func<CookieFileLease?>? CookieFileFactory { get; set; }

        public CookieFileLease? CreateCookieFile()
        {
            return CookieFileFactory?.Invoke();
        }
    }

    private sealed class TrackingCoordinator : IDisposable
    {
        public TrackingCoordinator()
        {
            Coordinator = new PlaybackCoordinator(CookieProvider);
        }

        public FakeCookieProvider CookieProvider { get; } = new();
        public PlaybackCoordinator Coordinator { get; }

        public void Dispose()
        {
            Coordinator.Dispose();
        }
    }
}