using System.Net;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class PlaybackSessionTests : IDisposable
{
    private readonly TrackingCoordinator _coordinator;
    private readonly FakeYouTubeMediaResolver _mediaResolver;
    private readonly FakeYouTubePlaybackProgressService _playbackProgress;
    private readonly FakePreferencesService _preferences;
    private readonly PlaybackSession _session;
    private readonly FakeSessionService _sessionService;
    private readonly FakeSponsorBlockService _sponsorBlock;
    private readonly FakeVideoEngagementService _videoEngagement;
    private readonly FakeYouTubeRatingService _youtubeRating;

    public PlaybackSessionTests()
    {
        _coordinator = new TrackingCoordinator();
        _preferences = new FakePreferencesService();
        _sponsorBlock = new FakeSponsorBlockService();
        _playbackProgress = new FakeYouTubePlaybackProgressService();
        _videoEngagement = new FakeVideoEngagementService();
        _youtubeRating = new FakeYouTubeRatingService();
        _sessionService = new FakeSessionService(new AccountSession(true, "Test User", "https://avatar", true));
        _mediaResolver = new FakeYouTubeMediaResolver();

        _session = new PlaybackSession(
            _coordinator.Coordinator,
            _preferences,
            _sponsorBlock,
            _playbackProgress,
            _videoEngagement,
            _youtubeRating,
            _sessionService,
            mediaResolver: _mediaResolver);
    }

    public void Dispose()
    {
        _session.Dispose();
        _coordinator.Dispose();
    }

    [Fact]
    public void Start_InitializesSessionState_AndFiresVideoChanged()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "Never Gonna Give You Up");
        var v2 = CreateVideo("abc123_X-yZ", "Second Video");
        var request = new PlaybackRequest([v1, v2]);

        VideoSummary? changedVideo = null;
        var changedIndex = -1;
        _session.VideoChanged += (v, idx) =>
        {
            changedVideo = v;
            changedIndex = idx;
        };

        _session.Start(request);

        Assert.Same(request, _session.Request);
        Assert.Equal(v1, _session.CurrentVideo);
        Assert.Equal(0, _session.CurrentPlaylistIndex);
        Assert.False(_session.HasMedia);
        Assert.Equal(v1, changedVideo);
        Assert.Equal(0, changedIndex);
    }

    [Fact]
    public void Start_InitializesSessionAtEffectiveStartIndex()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "First Video");
        var v2 = CreateVideo("abc123_X-yZ", "Second Video");
        var request = new PlaybackRequest([v1, v2], 1);
        VideoSummary? changedVideo = null;
        var changedIndex = -1;
        _session.VideoChanged += (video, index) =>
        {
            changedVideo = video;
            changedIndex = index;
        };

        _session.Start(request);

        Assert.Same(request, _session.Request);
        Assert.Equal(v2, _session.CurrentVideo);
        Assert.Equal(1, _session.CurrentPlaylistIndex);
        Assert.Equal(v2, changedVideo);
        Assert.Equal(1, changedIndex);
    }


    [Fact]
    public void Start_WithCookieProvider_LeasesCookieFileAndExposesCookieFilePath()
    {
        const string cookiePath = "/tmp/test-cookies.txt";
        var isDisposed = false;
        _coordinator.CookieProvider.CookieFileFactory = () =>
            new CookieFileLease(cookiePath, onDisposed: () => isDisposed = true);

        Assert.Null(_session.CookieFilePath);

        var request = new PlaybackRequest([CreateVideo("dQw4w9WgXcQ", "Never Gonna Give You Up")]);
        _session.Start(request);

        Assert.Equal(cookiePath, _session.CookieFilePath);

        _session.EndSession();

        Assert.Null(_session.CookieFilePath);
        Assert.True(isDisposed);
    }

    [Fact]
    public void IsSameVideoPlaying_ReturnsTrueOnlyWhenActiveSessionMatchesTargetVideo()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "Never Gonna Give You Up");
        var v2 = CreateVideo("abc123_X-yZ", "Second Video");

        Assert.False(_session.IsSameVideoPlaying(new PlaybackRequest([v1])));

        _session.Start(new PlaybackRequest([v1]));
        Assert.True(_session.IsSameVideoPlaying(new PlaybackRequest([v1])));
        Assert.True(_session.IsSameVideoPlaying(new PlaybackRequest([v1, v2])));
        Assert.False(_session.IsSameVideoPlaying(new PlaybackRequest([v2])));
        Assert.False(_session.IsSameVideoPlaying(new PlaybackRequest([v1, v2], 1)));

        _session.EndSession();
        Assert.False(_session.IsSameVideoPlaying(new PlaybackRequest([v1])));
    }

    [Fact]
    public void IsSameVideoPlaying_ReturnsFalseAfterFailure()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "Never Gonna Give You Up");
        _session.Start(new PlaybackRequest([v1]));
        Assert.True(_session.IsSameVideoPlaying(new PlaybackRequest([v1])));

        _session.Fail("Network error");
        Assert.False(_session.IsSameVideoPlaying(new PlaybackRequest([v1])));
    }

    [Fact]
    public void UpdatePlayback_UpdatesCoordinator_AndAdvancesPlaylistOnVideoChange()
    {
        var v1 = CreateVideo("dQw4w9WgXcQ", "Video 1");
        var v2 = CreateVideo("abc123_X-yZ", "Video 2");
        var request = new PlaybackRequest([v1, v2]);
        _session.Start(request);

        var state1 = CreateState(0, 10);
        _session.UpdatePlayback(state1);

        Assert.True(_session.HasMedia);
        Assert.Equal(state1, _session.LastPlaybackState);
        Assert.Single(_coordinator.PresenceUpdates);
        Assert.Equal(0, _coordinator.PresenceUpdates[0].PlaylistIndex);
        Assert.Equal(TimeSpan.FromSeconds(10), _coordinator.PresenceUpdates[0].Position);

        VideoSummary? changedVideo = null;
        var changedIndex = -1;
        _session.VideoChanged += (v, idx) =>
        {
            changedVideo = v;
            changedIndex = idx;
        };

        var state2 = CreateState(1, 5, 240);
        _session.UpdatePlayback(state2);

        Assert.Equal(1, _session.CurrentPlaylistIndex);
        Assert.Equal(v2, _session.CurrentVideo);
        Assert.Equal(v2, changedVideo);
        Assert.Equal(1, changedIndex);
    }

    [Fact]
    public void UpdateQueue_UpdatesRequest_AndFiresQueueUpdated()
    {
        var v1 = CreateVideo("vid1", "V1");
        var v2 = CreateVideo("vid2", "V2");
        _session.Start(new PlaybackRequest([v1, v2]));

        PlaybackRequest? updatedRequest = null;
        _session.QueueUpdated += req => updatedRequest = req;

        var v3 = CreateVideo("vid3", "V3");
        _session.UpdateQueue([v1, v2, v3]);

        Assert.NotNull(_session.Request);
        Assert.Equal(3, _session.Request.Videos.Length);
        Assert.Equal(v3, _session.Request.Videos[2]);
        Assert.Same(_session.Request, updatedRequest);
    }

    [Fact]
    public void UpdateQueue_RemoveAppendAndReorderWhilePlayingKeepsIdentityCoherent()
    {
        var first = CreateVideo("vid1", "First");
        var second = CreateVideo("vid2", "Second");
        var third = CreateVideo("vid3", "Third");
        _session.Start(new PlaybackRequest([first, second]));
        _session.UpdatePlayback(CreateState(1, 20));

        _session.UpdateQueue([first]);
        Assert.Equal("vid1", _session.CurrentVideo?.Id);
        Assert.Equal(0, _session.CurrentPlaylistIndex);

        _session.UpdateQueue([first, third]);
        Assert.Equal("vid1", _session.CurrentVideo?.Id);
        Assert.Equal(0, _session.CurrentPlaylistIndex);

        _session.UpdateQueue([third, first]);
        Assert.Equal("vid1", _session.CurrentVideo?.Id);
        Assert.Equal(1, _session.CurrentPlaylistIndex);
        var latestPresence = _coordinator.PresenceCalls[^1];
        Assert.Equal("vid1", latestPresence.Request.Videos[latestPresence.State.PlaylistIndex].Id);
        Assert.Equal(1, latestPresence.State.PlaylistIndex);
    }

    [Fact]
    public void EndSession_ResetsState_AndFiresSessionEnded()
    {
        var v1 = CreateVideo("vid1", "V1");
        _session.Start(new PlaybackRequest([v1]));

        var endedFired = false;
        _session.SessionEnded += () => endedFired = true;

        _session.EndSession();

        Assert.True(endedFired);
        Assert.Null(_session.Request);
        Assert.Null(_session.CurrentVideo);
        Assert.Equal(-1, _session.CurrentPlaylistIndex);
        Assert.False(_session.HasMedia);
    }

    [Fact]
    public void Fail_ResetsState_AndFiresFailed()
    {
        var v1 = CreateVideo("vid1", "V1");
        _session.Start(new PlaybackRequest([v1]));

        string? failedDetail = null;
        _session.Failed += detail => failedDetail = detail;

        _session.Fail("Codec error");

        Assert.Equal("Codec error", failedDetail);
        Assert.Null(_session.Request);
        Assert.Null(_session.CurrentVideo);
    }

    [Fact]
    public void Resume_AutoResume_SeeksToPosition_AndSetsRestartPrompt()
    {
        _preferences.Current = _preferences.Current with
        {
            ResumePlaybackAutomatically = true,
            ResumePlaybackOnDemand = false
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _playbackProgress.Progress[video.Id] =
            new YouTubePlaybackProgress(null, TimeSpan.FromSeconds(60), false);

        double? soughtPosition = null;
        _session.SeekRequested += (pos, _) => soughtPosition = pos;

        var promptMode = ResumePromptMode.None;
        _session.ResumePromptChanged += (mode, _) => promptMode = mode;

        _session.Start(new PlaybackRequest([video]));

        var state = CreateState(0, 1, 120);
        _session.UpdatePlayback(state);

        Assert.Equal(60, soughtPosition);
        Assert.Equal(ResumePromptMode.Restart, _session.ResumePrompt);
        Assert.Equal(ResumePromptMode.Restart, promptMode);
        Assert.True(_session.CanRestart);
        Assert.False(_session.CanResume);

        soughtPosition = null;
        var restarted = _session.TryRestart();

        Assert.True(restarted);
        Assert.Equal(0, soughtPosition);
        Assert.Equal(ResumePromptMode.None, _session.ResumePrompt);
    }

    [Fact]
    public void Resume_ManualResume_SetsPrompt_AndSeeksWhenTryResumeInvoked()
    {
        _preferences.Current = _preferences.Current with
        {
            ResumePlaybackAutomatically = false,
            ResumePlaybackOnDemand = true
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _playbackProgress.Progress[video.Id] =
            new YouTubePlaybackProgress(null, TimeSpan.FromSeconds(50), false);

        double? soughtPosition = null;
        _session.SeekRequested += (pos, _) => soughtPosition = pos;

        _session.Start(new PlaybackRequest([video]));

        var state = CreateState(0, 1, 200);
        _session.UpdatePlayback(state);

        Assert.Null(soughtPosition);
        Assert.Equal(ResumePromptMode.Resume, _session.ResumePrompt);
        Assert.Equal(TimeSpan.FromSeconds(50), _session.ResumePosition);
        Assert.True(_session.CanResume);

        var resumed = _session.TryResume();

        Assert.True(resumed);
        Assert.Equal(50, soughtPosition);
        Assert.Equal(ResumePromptMode.None, _session.ResumePrompt);
    }

    [Fact]
    public void Resume_CompletedVideoDoesNotResumeEvenWhenYouTubeReturnsPosition()
    {
        _preferences.Current = _preferences.Current with
        {
            ResumePlaybackAutomatically = true,
            ResumePlaybackOnDemand = false
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _playbackProgress.Progress[video.Id] =
            new YouTubePlaybackProgress(1, TimeSpan.FromSeconds(50), true);

        var seekCount = 0;
        _session.SeekRequested += (_, _) => seekCount++;

        _session.Start(new PlaybackRequest([video]));
        _session.UpdatePlayback(CreateState(0, 1, 200));

        Assert.Equal(0, seekCount);
        Assert.Equal(ResumePromptMode.None, _session.ResumePrompt);
        Assert.False(_session.CanResume);
        Assert.False(_session.CanRestart);
    }

    [Fact]
    public void Resume_DismissResumePrompt_ClearsPromptState()
    {
        _preferences.Current = _preferences.Current with
        {
            ResumePlaybackAutomatically = false,
            ResumePlaybackOnDemand = true
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _playbackProgress.Progress[video.Id] =
            new YouTubePlaybackProgress(null, TimeSpan.FromSeconds(30), false);

        _session.Start(new PlaybackRequest([video]));
        _session.UpdatePlayback(CreateState(0, 1, 100));

        Assert.Equal(ResumePromptMode.Resume, _session.ResumePrompt);

        _session.DismissResumePrompt();

        Assert.Equal(ResumePromptMode.None, _session.ResumePrompt);
        Assert.False(_session.CanResume);
    }

    [Fact]
    public async Task SponsorBlock_AutoSkipsSegment_WhenEnabled()
    {
        _preferences.Current = _preferences.Current with
        {
            SponsorBlockAutoSkipEnabled = true,
            SponsorBlockSegmentDisplayEnabled = true,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        var segment = new SponsorBlockSegment("seg1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(25),
            SponsorBlockCategories.Sponsor);
        _sponsorBlock.Segments[video.Id] = [segment];

        double? soughtPosition = null;
        _session.SeekRequested += (pos, _) => soughtPosition = pos;

        SponsorBlockSegment? autoSkipped = null;
        _session.SponsorBlockAutoSkipped += seg => autoSkipped = seg;

        _session.Start(new PlaybackRequest([video]));

        await WaitForAsync(() => _session.SponsorBlockSegments.Count > 0);
        Assert.Single(_session.SponsorBlockSegments);

        var state = CreateState(0, 12, 100);
        _session.UpdatePlayback(state);

        Assert.Equal(25, soughtPosition);
        Assert.Equal(segment, autoSkipped);
    }

    [Fact]
    public async Task SponsorBlock_ManualPrompt_And_TrySkipManualSegment()
    {
        _preferences.Current = _preferences.Current with
        {
            SponsorBlockAutoSkipEnabled = false,
            SponsorBlockSegmentDisplayEnabled = true,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        var segment = new SponsorBlockSegment("seg1", TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(35),
            SponsorBlockCategories.Sponsor);
        _sponsorBlock.Segments[video.Id] = [segment];

        SponsorBlockSegment? promptSegment = null;
        _session.SponsorBlockPromptChanged += seg => promptSegment = seg;

        _session.Start(new PlaybackRequest([video]));

        await WaitForAsync(() => _session.SponsorBlockSegments.Count > 0);

        var state = CreateState(0, 20, 100);
        _session.UpdatePlayback(state);

        Assert.Equal(segment, _session.ActiveManualSegment);
        Assert.Equal(segment, promptSegment);

        double? soughtPosition = null;
        _session.SeekRequested += (pos, _) => soughtPosition = pos;

        var skipped = _session.TrySkipManualSegment();

        Assert.True(skipped);
        Assert.Equal(35, soughtPosition);
        Assert.Null(_session.ActiveManualSegment);
    }

    [Fact]
    public async Task Engagement_WhenDisabledWhileLookupIsPending_DiscardsLateResult()
    {
        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        var pending = new TaskCompletionSource<VideoEngagement?>();
        _videoEngagement.Pending = pending;
        _preferences.UpdatePreferences(_preferences.Current with { RydEnabled = true });
        var changes = new List<VideoEngagement?>();
        _session.EngagementChanged += changes.Add;

        _session.Start(new PlaybackRequest([video]));
        Assert.Equal(1, _videoEngagement.CallCount);

        _preferences.UpdatePreferences(new AppPreferences { RydEnabled = false });
        await Task.Run(() => pending.SetResult(new VideoEngagement(5000, 120)));

        Assert.Null(_session.Engagement);
        Assert.DoesNotContain(changes, engagement => engagement is not null);
    }

    [Fact]
    public async Task EngagementAndVoting_LoadsCounts_AndHandlesVotingLifecycle()
    {
        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _preferences.UpdatePreferences(_preferences.Current with { RydEnabled = true });
        _mediaResolver.LikeCounts[video.Id] = 5000;
        _videoEngagement.Engagements[video.Id] = new VideoEngagement(null, 120);
        _youtubeRating.Ratings[video.Id] = YouTubeRatingState.None;

        _session.Start(new PlaybackRequest([video]));

        await WaitForAsync(() => _session.Engagement is { Likes: not null, Dislikes: not null });

        Assert.True(_session.CanVote);
        Assert.Equal(5000, _session.Engagement?.Likes);
        Assert.Equal(120, _session.Engagement?.Dislikes);
        Assert.False(_mediaResolver.LastForceRefresh);
        Assert.Equal(YouTubeRatingState.None, _session.RatingState);

        var likeResult = await _session.SubmitVoteAsync(VideoVote.Like);
        Assert.True(likeResult);
        Assert.Equal(YouTubeRatingState.Like, _session.RatingState);
        Assert.Equal(YouTubeRatingState.Like, _youtubeRating.Ratings[video.Id]);
        await WaitForAsync(() => _mediaResolver.LastForceRefresh);

        var removeResult = await _session.SubmitVoteAsync(VideoVote.Like);
        Assert.True(removeResult);
        Assert.Equal(YouTubeRatingState.None, _session.RatingState);
        Assert.Equal(YouTubeRatingState.None, _youtubeRating.Ratings[video.Id]);

        var dislikeResult = await _session.SubmitVoteAsync(VideoVote.Dislike);
        Assert.True(dislikeResult);
        Assert.Equal(YouTubeRatingState.Dislike, _session.RatingState);
        Assert.Equal(YouTubeRatingState.Dislike, _youtubeRating.Ratings[video.Id]);
    }

    [Fact]
    public async Task EngagementAndVoting_WhenNotSignedIn_DisablesVoting()
    {
        _sessionService.Current = AccountSession.SignedOut;
        var video = CreateVideo("dQw4w9WgXcQ", "Video");

        _session.Start(new PlaybackRequest([video]));

        Assert.False(_session.CanVote);

        var result = await _session.SubmitVoteAsync(VideoVote.Like);
        Assert.False(result);
    }

    [Fact]
    public async Task Engagement_WhenRydDisabled_LoadsLikesFromYoutubeApiAndClearsOnlyDislikesOnToggle()
    {
        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _mediaResolver.LikeCounts[video.Id] = 5000;
        _videoEngagement.Engagements[video.Id] = new VideoEngagement(null, 120);
        _preferences.UpdatePreferences(new AppPreferences { RydEnabled = false });

        Assert.False(_session.RydEnabled);
        _session.Start(new PlaybackRequest([video]));
        await WaitForAsync(() => _session.Engagement?.Likes == 5000);

        Assert.Equal(0, _videoEngagement.CallCount);
        Assert.Equal(5000, _session.Engagement?.Likes);
        Assert.Null(_session.Engagement?.Dislikes);

        var rydEvents = new List<bool>();
        _session.RydEnabledChanged += rydEvents.Add;

        _preferences.UpdatePreferences(new AppPreferences { RydEnabled = true });
        await WaitForAsync(() => _session.Engagement?.Dislikes == 120);

        Assert.True(_session.RydEnabled);
        Assert.Equal([true], rydEvents);
        Assert.Equal(1, _videoEngagement.CallCount);
        Assert.Equal(5000, _session.Engagement?.Likes);
        Assert.Equal(120, _session.Engagement?.Dislikes);

        _preferences.UpdatePreferences(new AppPreferences { RydEnabled = false });

        Assert.False(_session.RydEnabled);
        Assert.Equal(5000, _session.Engagement?.Likes);
        Assert.Null(_session.Engagement?.Dislikes);
        Assert.Equal([true, false], rydEvents);
    }

    [Fact]
    public async Task PreferencesChanged_UpdatesSponsorBlockAndResume()
    {
        _preferences.Current = _preferences.Current with
        {
            ResumePlaybackOnDemand = true,
            SponsorBlockSegmentDisplayEnabled = true,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _playbackProgress.Progress[video.Id] =
            new YouTubePlaybackProgress(null, TimeSpan.FromSeconds(30), false);
        _sponsorBlock.Segments[video.Id] =
        [
            new SponsorBlockSegment("seg1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20),
                SponsorBlockCategories.Sponsor)
        ];

        _session.Start(new PlaybackRequest([video]));
        await WaitForAsync(() => _session.SponsorBlockSegments.Count > 0);

        _session.UpdatePlayback(CreateState(0, 1, 100));
        Assert.Equal(ResumePromptMode.Resume, _session.ResumePrompt);
        Assert.Single(_session.SponsorBlockSegments);

        _preferences.UpdatePreferences(_preferences.Current with
        {
            ResumePlaybackAutomatically = false,
            ResumePlaybackOnDemand = false,
            SponsorBlockAutoSkipEnabled = false,
            SponsorBlockSegmentDisplayEnabled = false
        });

        Assert.Equal(ResumePromptMode.None, _session.ResumePrompt);
        Assert.Empty(_session.SponsorBlockSegments);
    }

    [Fact]
    public void Seek_FiresSeekRequestedWithPositionAndExactFlag()
    {
        double? requestedPos = null;
        bool? requestedExact = null;
        _session.SeekRequested += (pos, exact) =>
        {
            requestedPos = pos;
            requestedExact = exact;
        };

        _session.Seek(42.5, false);

        Assert.Equal(42.5, requestedPos);
        Assert.False(requestedExact);

        _session.Seek(100);
        Assert.Equal(100, requestedPos);
        Assert.True(requestedExact);
    }

    [Fact]
    public async Task NonYouTubeVideo_DoesNotFetchSponsorBlockOrEngagement()
    {
        _preferences.Current = _preferences.Current with
        {
            SponsorBlockAutoSkipEnabled = true,
            SponsorBlockSegmentDisplayEnabled = true,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        };

        var video = CreateVideo("local-file-path", "Local Video");
        _sponsorBlock.Segments[video.Id] =
        [
            new SponsorBlockSegment("seg1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20),
                SponsorBlockCategories.Sponsor)
        ];
        _videoEngagement.Engagements[video.Id] = new VideoEngagement(100, 10);

        _session.Start(new PlaybackRequest([video]));

        await Task.Delay(100);

        Assert.False(_session.CanVote);
        Assert.Null(_session.Engagement);
        Assert.Empty(_session.SponsorBlockSegments);
    }

    [Fact]
    public async Task VideoChange_CancelsPreviousAsyncLoads_AndPreventsStaleData()
    {
        _preferences.UpdatePreferences(_preferences.Current with
        {
            RydEnabled = true,
            SponsorBlockSegmentDisplayEnabled = true,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        });

        var v1 = CreateVideo("dQw4w9WgXcQ", "Video 1");
        var v2 = CreateVideo("abc123_X-yZ", "Video 2");

        _mediaResolver.LikeCounts[v1.Id] = 100;
        _mediaResolver.LikeCounts[v2.Id] = 200;
        _videoEngagement.Engagements[v1.Id] = new VideoEngagement(null, 1);
        _videoEngagement.Engagements[v2.Id] = new VideoEngagement(null, 2);

        _sponsorBlock.Segments[v1.Id] =
        [
            new SponsorBlockSegment("seg1", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
                SponsorBlockCategories.Sponsor)
        ];
        _sponsorBlock.Segments[v2.Id] =
        [
            new SponsorBlockSegment("seg2", TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(25),
                SponsorBlockCategories.Sponsor)
        ];

        _session.Start(new PlaybackRequest([v1, v2]));

        // Immediately switch to video 2 before video 1 loads
        _session.UpdatePlayback(CreateState(1));

        await WaitForAsync(() => _session.Engagement?.Likes == 200);

        Assert.Equal(200, _session.Engagement?.Likes);
        Assert.Equal("abc123_X-yZ", _session.CurrentVideo?.Id);
        Assert.Single(_session.SponsorBlockSegments);
        Assert.Equal("seg2", _session.SponsorBlockSegments[0].Id);
    }

    [Fact]
    public void TryResumeAndTryRestart_WhenNoPromptActive_ReturnFalse()
    {
        _session.Start(new PlaybackRequest([CreateVideo("dQw4w9WgXcQ", "Video")]));

        Assert.False(_session.TryResume());
        Assert.False(_session.TryRestart());
    }

    [Fact]
    public async Task DismissSponsorBlockPrompt_StaysHiddenDuringPlaybackUntilSegmentReentry()
    {
        _preferences.Current = _preferences.Current with
        {
            SponsorBlockAutoSkipEnabled = false,
            SponsorBlockSegmentDisplayEnabled = true,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        var segment = new SponsorBlockSegment("seg1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20),
            SponsorBlockCategories.Sponsor);
        _sponsorBlock.Segments[video.Id] = [segment];
        var promptChanges = new List<SponsorBlockSegment?>();
        _session.SponsorBlockPromptChanged += promptChanges.Add;

        _session.Start(new PlaybackRequest([video]));
        await WaitForAsync(() => _session.SponsorBlockSegments.Count > 0);

        _session.UpdatePlayback(CreateState(0, 12, 100));
        Assert.NotNull(_session.ActiveManualSegment);

        _session.DismissSponsorBlockPrompt();
        Assert.Null(_session.ActiveManualSegment);

        promptChanges.Clear();
        _session.UpdatePlayback(CreateState(0, 12.5, 100));
        Assert.Null(_session.ActiveManualSegment);
        Assert.Empty(promptChanges);

        _session.UpdatePlayback(CreateState(0, 20, 100));
        _session.UpdatePlayback(CreateState(0, 19.5, 100));
        Assert.Equal(segment, _session.ActiveManualSegment);
        Assert.Equal(segment, Assert.Single(promptChanges));
    }

    [Fact]
    public void TrySkipManualSegment_WhenManualSkipDisabled_ReturnsFalse()
    {
        _preferences.Current = _preferences.Current with
        {
            SponsorBlockAutoSkipEnabled = false,
            SponsorBlockSegmentDisplayEnabled = false
        };

        var video = CreateVideo("dQw4w9WgXcQ", "Video");
        _session.Start(new PlaybackRequest([video]));

        var result = _session.TrySkipManualSegment();
        Assert.False(result);
    }

    [Fact]
    public async Task Start_DirectLinkPlaceholder_EnrichesMetadataWhenDetailsLoad()
    {
        const string videoId = "6nrrN-xp2yM";
        var publishedAt = new DateTimeOffset(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
        var placeholder = VideoSummary.CreatePlaceholder(videoId, false, $"https://www.youtube.com/watch?v={videoId}");
        var pending = new TaskCompletionSource<YouTubeVideoDetailsResult>();
        _mediaResolver.PendingDetails[videoId] = pending;

        VideoSummary? updatedVideo = null;
        YouTubeVideoDetails? updatedDetails = null;
        _session.VideoMetadataUpdated += (video, details) =>
        {
            updatedVideo = video;
            updatedDetails = details;
        };

        _session.Start(new PlaybackRequest([placeholder]));

        Assert.Equal($"YouTube video {videoId}", _session.CurrentVideo?.Title);
        Assert.Equal("YouTube", _session.CurrentVideo?.ChannelName);
        Assert.Equal(TimeSpan.Zero, _session.CurrentVideo?.Duration);

        var loadedDetails = new YouTubeVideoDetails(
            "Full description",
            50_000,
            publishedAt,
            "Actual Video Title",
            "Actual Channel",
            8197,
            Duration: TimeSpan.FromMinutes(12),
            IsLive: false,
            ChannelUrl: "https://www.youtube.com/@actualchannel",
            ThumbnailUrl: "https://i.ytimg.com/vi/6nrrN-xp2yM/hqdefault.jpg");
        pending.SetResult(new YouTubeVideoDetailsResult(loadedDetails, true, "Loaded"));

        await WaitForAsync(() => updatedVideo is not null);

        Assert.NotNull(updatedVideo);
        Assert.Equal("Actual Video Title", updatedVideo.Title);
        Assert.Equal("Actual Channel", updatedVideo.ChannelName);
        Assert.Equal("https://www.youtube.com/@actualchannel", updatedVideo.ChannelUrl);
        Assert.Equal(TimeSpan.FromMinutes(12), updatedVideo.Duration);
        Assert.Equal("https://i.ytimg.com/vi/6nrrN-xp2yM/hqdefault.jpg", updatedVideo.ThumbnailUrl);
        Assert.Equal(publishedAt, updatedVideo.PublishedAt);
        Assert.Equal(new DateOnly(2026, 3, 15), updatedVideo.ApproximateUploadDate);
        Assert.Equal(updatedVideo, _session.CurrentVideo);
        Assert.Equal(updatedVideo, _session.Request?.Videos[0]);
        Assert.False(updatedDetails?.IsLive);
    }

    [Fact]
    public async Task Start_DirectLinkLiveStream_ReportsLiveFromDetailsAndKeepsZeroDuration()
    {
        const string videoId = "live1234567";
        var placeholder = VideoSummary.CreatePlaceholder(videoId, false, $"https://www.youtube.com/watch?v={videoId}");
        var pending = new TaskCompletionSource<YouTubeVideoDetailsResult>();
        _mediaResolver.PendingDetails[videoId] = pending;

        VideoSummary? updatedVideo = null;
        YouTubeVideoDetails? updatedDetails = null;
        _session.VideoMetadataUpdated += (video, details) =>
        {
            updatedVideo = video;
            updatedDetails = details;
        };

        _session.Start(new PlaybackRequest([placeholder]));

        var liveDetails = new YouTubeVideoDetails(
            "Live description",
            1200,
            null,
            "24/7 Live Radio",
            "Live Channel",
            500,
            Duration: TimeSpan.FromHours(1),
            IsLive: true,
            ChannelUrl: "https://www.youtube.com/@livechannel");
        pending.SetResult(new YouTubeVideoDetailsResult(liveDetails, true, "Loaded"));

        await WaitForAsync(() => updatedVideo is not null);

        Assert.NotNull(updatedVideo);
        Assert.Equal("24/7 Live Radio", updatedVideo.Title);
        Assert.Equal("Live Channel", updatedVideo.ChannelName);
        Assert.Equal(TimeSpan.Zero, updatedVideo.Duration);
        Assert.True(updatedDetails?.IsLive);
    }

    [Fact]
    public void VideoSummary_WithDetails_PreservesExistingNonPlaceholderMetadata()
    {
        var existing = new VideoSummary(
            "dQw4w9WgXcQ",
            "Original Title",
            "Original Channel",
            TimeSpan.FromMinutes(3),
            "https://thumb.example/existing.jpg",
            false,
            "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            ChannelUrl: "https://www.youtube.com/@original");
        var details = new YouTubeVideoDetails(
            "Desc",
            100,
            null,
            "Different Title",
            "Different Channel",
            Duration: TimeSpan.FromMinutes(9),
            ChannelUrl: "https://www.youtube.com/@different",
            ThumbnailUrl: "https://thumb.example/different.jpg");

        var result = existing.WithDetails(details);

        Assert.Same(existing, result);
    }

    private static VideoSummary CreateVideo(string id, string title)
    {
        return new VideoSummary(id, title, "Channel", TimeSpan.FromMinutes(3), "placeholder://thumb", false);
    }

    private static LibMpvPlaybackState CreateState(
        int playlistIndex = 0,
        double positionSeconds = 0,
        double durationSeconds = 180,
        bool isPaused = false)
    {
        return new LibMpvPlaybackState(
            playlistIndex,
            TimeSpan.FromSeconds(positionSeconds),
            TimeSpan.FromSeconds(durationSeconds),
            isPaused,
            false,
            100,
            1,
            true,
            true,
            false,
            [],
            []);
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var start = Environment.TickCount64;
        while (!condition() && Environment.TickCount64 - start < timeoutMs) await Task.Delay(20);
    }

    private sealed class TrackingCoordinator : IDisposable
    {
        private readonly TrackingPresence _presence = new();
        private readonly TrackingTelemetry _telemetry = new();

        public TrackingCoordinator()
        {
            Coordinator = new PlaybackCoordinator(CookieProvider, _presence, _telemetry);
        }

        public PlaybackCoordinator Coordinator { get; }
        public TrackingCookieProvider CookieProvider { get; } = new();

        public List<PlaybackPresenceState> PresenceUpdates => _presence.SetCalls.Select(c => c.State).ToList();
        public List<(PlaybackRequest Request, PlaybackPresenceState State)> PresenceCalls => _presence.SetCalls;

        public void Dispose()
        {
            Coordinator.Dispose();
        }
    }

    private sealed class FakePreferencesService : IPreferencesService
    {
        public AppPreferences Current { get; set; } = new();
        public event EventHandler<AppPreferences>? PreferencesChanged;

        public AppPreferences GetPreferences()
        {
            return Current;
        }

        public void SavePreferences(AppPreferences preferences)
        {
            UpdatePreferences(preferences);
        }

        public void UpdatePreferences(AppPreferences preferences)
        {
            Current = preferences;
            PreferencesChanged?.Invoke(this, preferences);
        }
    }

    private sealed class FakeSponsorBlockService : ISponsorBlockService
    {
        public Dictionary<string, IReadOnlyList<SponsorBlockSegment>> Segments { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<SponsorBlockSegment>> GetSegmentsAsync(
            string videoId,
            IReadOnlyCollection<string> categories,
            CancellationToken cancellationToken = default)
        {
            if (Segments.TryGetValue(videoId, out var segs))
                return Task.FromResult(segs);

            return Task.FromResult<IReadOnlyList<SponsorBlockSegment>>([]);
        }
    }

    private sealed class FakeYouTubePlaybackProgressService : IYouTubePlaybackProgressService
    {
        public Dictionary<string, YouTubePlaybackProgress?> Progress { get; } = new(StringComparer.Ordinal);

        public Task<YouTubePlaybackProgress?> GetAsync(
            string videoId,
            CancellationToken cancellationToken = default)
        {
            Progress.TryGetValue(videoId, out var progress);
            return Task.FromResult(progress);
        }
    }

    private sealed class FakeVideoEngagementService : IVideoEngagementService
    {
        public Dictionary<string, VideoEngagement> Engagements { get; } = new(StringComparer.Ordinal);
        public int CallCount { get; private set; }
        public TaskCompletionSource<VideoEngagement?>? Pending { get; set; }

        public Task<VideoEngagement?> GetEngagementAsync(string videoId, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (Pending is not null)
                return Pending.Task;
            Engagements.TryGetValue(videoId, out var engagement);
            return Task.FromResult(engagement);
        }
    }

    private sealed class FakeYouTubeMediaResolver : IYouTubeMediaResolver
    {
        public Dictionary<string, long?> LikeCounts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, TaskCompletionSource<YouTubeVideoDetailsResult>> PendingDetails { get; } =
            new(StringComparer.Ordinal);
        public bool LastForceRefresh { get; private set; }

        public Task<YouTubeMediaResolutionResult> ResolveMediaAsync(string videoId, string? preferredQuality = null,
            bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<YouTubeMediaResolutionResult> ResolveStockMediaAsync(string videoId,
            string? preferredQuality = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<YouTubeVideoDetailsResult> GetVideoDetailsAsync(string videoId, bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            LastForceRefresh = forceRefresh;
            if (PendingDetails.TryGetValue(videoId, out var pending))
                return pending.Task;
            LikeCounts.TryGetValue(videoId, out var likeCount);
            return Task.FromResult(new YouTubeVideoDetailsResult(
                new YouTubeVideoDetails("Desc", 100, null, "Title", "Channel", likeCount),
                true,
                "Loaded"));
        }

        public Task<IReadOnlyList<string>> GetQualityTracksAsync(string videoId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public void PreloadUpcoming(IReadOnlyList<string> videoIds, int maxCount = 3)
        {
        }

        public void Invalidate(string videoId)
        {
        }
    }

    private sealed class FakeYouTubeRatingService : IYouTubeRatingService
    {
        public Dictionary<string, YouTubeRatingState> Ratings { get; } = new(StringComparer.Ordinal);

        public Task<YouTubeRatingState> GetRatingStateAsync(string videoId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Ratings.TryGetValue(videoId, out var rating) ? rating : YouTubeRatingState.None);
        }

        public Task<bool> SubmitVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default)
        {
            Ratings[videoId] = vote == VideoVote.Like ? YouTubeRatingState.Like : YouTubeRatingState.Dislike;
            return Task.FromResult(true);
        }

        public Task<bool> RemoveVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default)
        {
            Ratings[videoId] = YouTubeRatingState.None;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSessionService(AccountSession initial) : ISessionService
    {
        public AccountSession Current { get; set; } = initial;
        public event EventHandler? SessionChanged;

        public AccountSession GetCurrentSession()
        {
            return Current;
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
            Current = AccountSession.SignedOut;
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
        public List<(PlaybackRequest Request, IYouTubePlaybackTelemetrySession Session)> Sessions { get; } = [];

        public IYouTubePlaybackTelemetrySession Start(PlaybackRequest request)
        {
            var session = new TrackingTelemetrySession(request);
            Sessions.Add((request, session));
            return session;
        }

        public void Dispose()
        {
        }

        private sealed class TrackingTelemetrySession(PlaybackRequest request) : IYouTubePlaybackTelemetrySession
        {
            public PlaybackRequest Request { get; } = request;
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
    }


    private sealed class TrackingCookieProvider : ICookieFileProvider
    {
        public Func<CookieFileLease?>? CookieFileFactory { get; set; }

        public CookieFileLease? CreateCookieFile()
        {
            return CookieFileFactory?.Invoke();
        }
    }
}