using System.Collections.Immutable;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player;

/// <summary>
///     Deep playback engine managing end-to-end playback lifecycle and sidecars.
///     Internally grouped in two regions (no public API split):
///     session infrastructure (telemetry, presence, cookie leasing, queue plumbing,
///     coordinator/process-lifetime bridging) vs. content sidecars (SponsorBlock
///     auto-skipping and prompts, watch progress and resume calculation, video
///     engagement/ratings, and playlist progression).
/// </summary>
public sealed class PlaybackSession : IDisposable
{
    /// <summary>Mirrors <c>PlayerResumeState</c>'s default resume minimum: positions at or below this are "from the start".</summary>
    private const double MinimumResumeSeconds = 5;

    /// <summary>Positions leaving at most this (or 10% of short media, whichever is smaller) are treated as finished.</summary>
    private const double ResumeEndEpsilonSeconds = 10;

    private static readonly ILogger Logger = Log.ForContext<PlaybackSession>();

    public PlaybackSession(
        PlaybackCoordinator coordinator,
        IPreferencesService preferences,
        ISponsorBlockService sponsorBlock,
        IYouTubePlaybackProgressService playbackProgress,
        IVideoEngagementService videoEngagement,
        IYouTubeRatingService youtubeRating,
        ISessionService session,
        DesktopMediaIntegration? desktopMedia = null,
        ILibraryService? library = null,
        IYouTubeMediaResolver? mediaResolver = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _sponsorBlock = sponsorBlock ?? throw new ArgumentNullException(nameof(sponsorBlock));
        _playbackProgress = playbackProgress ?? throw new ArgumentNullException(nameof(playbackProgress));
        _videoEngagement = videoEngagement ?? throw new ArgumentNullException(nameof(videoEngagement));
        _youtubeRating = youtubeRating ?? throw new ArgumentNullException(nameof(youtubeRating));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _desktopMedia = desktopMedia;
        _library = library;
        _mediaResolver = mediaResolver;

        RydEnabled = _preferences.GetPreferences().RydEnabled;
        _preferences.PreferencesChanged += OnPreferencesChanged;
    }

    public PlaybackSession(
        PlayerDependencies dependencies,
        DesktopMediaIntegration? desktopMedia = null)
        : this(
            (dependencies ?? throw new ArgumentNullException(nameof(dependencies))).PlaybackCoordinator,
            dependencies.Preferences,
            dependencies.SponsorBlock,
            dependencies.PlaybackProgress,
            dependencies.VideoEngagement,
            dependencies.YouTubeRating,
            dependencies.Session,
            desktopMedia,
            dependencies.Library,
            dependencies.MediaResolver)
    {
    }

    public PlaybackRequest? Request { get; private set; }
    public VideoSummary? CurrentVideo { get; private set; }
    public int CurrentPlaylistIndex { get; private set; } = -1;
    public string? CookieFilePath => _cookieFile?.Path;
    public bool HasMedia { get; private set; }
    public LibMpvPlaybackState? LastPlaybackState { get; private set; }

    public VideoEngagement? Engagement { get; private set; }
    public bool RydEnabled { get; private set; }
    public YouTubeRatingState RatingState { get; private set; } = YouTubeRatingState.None;

    public bool CanVote => CurrentVideo is { } v &&
                           PlaybackRequest.LooksLikeYouTubeVideoId(v.Id) &&
                           _session.GetCurrentSession().IsSignedIn;

    public IReadOnlyList<SponsorBlockSegment> SponsorBlockSegments { get; private set; } = [];
    public IReadOnlyList<LibMpvChapter> Chapters { get; private set; } = [];
    public SponsorBlockSegment? ActiveManualSegment { get; private set; }

    public ResumePromptMode ResumePrompt { get; private set; } = ResumePromptMode.None;
    public TimeSpan ResumePosition { get; private set; } = TimeSpan.Zero;
    public bool CanResume => ResumePrompt == ResumePromptMode.Resume;
    public bool CanRestart => ResumePrompt == ResumePromptMode.Restart;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _preferences.PreferencesChanged -= OnPreferencesChanged;
        Reset();
    }

    /// <summary>
    ///     Returns <c>true</c> when the target video of <paramref name="request" /> matches the
    ///     currently active video in this session.
    /// </summary>
    public bool IsSameVideoPlaying(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || CurrentVideo is null || request.Videos.IsDefaultOrEmpty)
            return false;

        var targetVideo = PlaybackCoordinator.GetVideoAt(request, request.EffectiveStartIndex);
        return targetVideo is not null &&
               !string.IsNullOrWhiteSpace(targetVideo.Id) &&
               string.Equals(CurrentVideo.Id, targetVideo.Id, StringComparison.Ordinal);
    }

    public event Action<VideoSummary, int>? VideoChanged;
    public event Action<VideoSummary, YouTubeVideoDetails>? VideoMetadataUpdated;
    public event Action? SessionEnded;
    public event Action<string>? Failed;
    public event Action<PlaybackRequest>? QueueUpdated;
    public event Action<double, bool>? SeekRequested;
    public event Action<VideoEngagement?>? EngagementChanged;
    public event Action<bool>? RydEnabledChanged;
    public event Action<YouTubeRatingState>? RatingStateChanged;
    public event Action<IReadOnlyList<SponsorBlockSegment>>? SponsorBlockSegmentsChanged;
    public event Action<IReadOnlyList<LibMpvChapter>>? ChaptersChanged;
    public event Action<SponsorBlockSegment?>? SponsorBlockPromptChanged;
    public event Action<SponsorBlockSegment>? SponsorBlockAutoSkipped;
    public event Action<ResumePromptMode, TimeSpan>? ResumePromptChanged;

    #region Session infrastructure sidecars (telemetry / presence / cookies / queue plumbing)

    private readonly PlaybackCoordinator _coordinator;
    private readonly DesktopMediaIntegration? _desktopMedia;
    private readonly IPreferencesService _preferences;
    private readonly ISessionService _session;
    private CookieFileLease? _cookieFile;
    private bool _disposed;
    private string? _lastPlaybackVideoId;
    private CancellationTokenSource? _loadCts;
    private long _loadVersion;
    private long _playbackId;

    #endregion

    #region Content sidecars (SponsorBlock / resume / engagement / playlist)

    private readonly HashSet<string> _autoSkippedSegmentIds = new(StringComparer.Ordinal);
    private readonly IYouTubePlaybackProgressService _playbackProgress;
    private readonly ISponsorBlockService _sponsorBlock;
    private readonly IVideoEngagementService _videoEngagement;
    private readonly IYouTubeRatingService _youtubeRating;
    private readonly ILibraryService? _library;
    private readonly IYouTubeMediaResolver? _mediaResolver;
    private bool _hadSeek;
    private bool _handledResumeForCurrentVideo;
    private bool _playbackProgressLoaded;
    private SponsorBlockSegment? _previousManualSegment;
    private string _sponsorBlockConfigurationKey = string.Empty;
    private bool _wasPaused;
    private YouTubePlaybackProgress? _youtubePlaybackProgress;

    #endregion

    #region Session infrastructure (telemetry / presence / cookies / queue plumbing)

    public void Start(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed) return;

        if (request.Videos.IsDefaultOrEmpty)
        {
            Fail("Nothing to play. Choose a video to start playback.");
            return;
        }

        var firstVideo = PlaybackCoordinator.GetVideoAt(request, request.EffectiveStartIndex);
        if (firstVideo is null || string.IsNullOrWhiteSpace(firstVideo.Id))
        {
            Fail("That video is missing its id, so playback cannot start.");
            return;
        }

        Reset();
        Request = request;
        CurrentPlaylistIndex = request.EffectiveStartIndex;
        CurrentVideo = firstVideo;
        HasMedia = false;
        _playbackId = _coordinator.RegisterActivePlayback(request);
        _cookieFile = _coordinator.AcquireCookieFileLease();

        LoadVideo(firstVideo);
        VideoChanged?.Invoke(firstVideo, request.EffectiveStartIndex);
    }

    public void UpdatePlayback(LibMpvPlaybackState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (_disposed) return;

        HasMedia = state.HasMedia;

        var coherentIndex = state.PlaylistIndex;
        if (Request is not null &&
            PlaybackCoordinator.TryResolveVideoChange(
                Request,
                CurrentPlaylistIndex,
                CurrentVideo?.Id,
                state.PlaylistIndex,
                out var video,
                out var videoChanged) &&
            video is not null)
        {
            CurrentPlaylistIndex = state.PlaylistIndex;
            CurrentVideo = video;
            coherentIndex = CurrentPlaylistIndex;

            if (videoChanged)
            {
                LoadVideo(video);
                VideoChanged?.Invoke(video, state.PlaylistIndex);
            }
        }

        var coherentState = new PlaybackPresenceState(
            coherentIndex,
            state.Position,
            state.Duration,
            state.IsPaused,
            state.Speed,
            DateTimeOffset.UtcNow);

        if (Request is not null && state.HasMedia && _playbackId != 0)
            _coordinator.UpdateActivePlayback(_playbackId, coherentState, CurrentVideo?.Id);

        var coherentPlaybackState = coherentIndex == state.PlaylistIndex
            ? state
            : state with { PlaylistIndex = coherentIndex };
        _desktopMedia?.UpdatePlayback(Request, coherentPlaybackState);

        if (state.HasMedia && CurrentVideo is not null)
        {
            EvaluateResume(coherentPlaybackState);
            EvaluateSponsorBlock(coherentPlaybackState);
        }

        _lastPlaybackVideoId = CurrentVideo?.Id;
        _wasPaused = state.IsPaused;
        LastPlaybackState = coherentPlaybackState;
    }

    public void UpdateQueue(ImmutableArray<VideoSummary> newVideos)
    {
        if (_disposed || Request is null) return;
        if (newVideos.IsDefaultOrEmpty) return;

        var currentId = CurrentVideo?.Id;
        var newIndex = -1;
        if (currentId is not null)
            for (var i = 0; i < newVideos.Length; i++)
                if (newVideos[i].Id == currentId)
                {
                    newIndex = i;
                    break;
                }

        if (newIndex < 0)
            newIndex = Math.Clamp(CurrentPlaylistIndex, 0, newVideos.Length - 1);

        var previousVideoId = CurrentVideo?.Id;
        Request = new PlaybackRequest(newVideos, newIndex);
        CurrentPlaylistIndex = newIndex;
        CurrentVideo = newVideos[newIndex];
        if (!string.Equals(previousVideoId, CurrentVideo.Id, StringComparison.Ordinal))
        {
            LoadVideo(CurrentVideo);
            VideoChanged?.Invoke(CurrentVideo, CurrentPlaylistIndex);
        }

        _coordinator.UpdateActivePlaybackQueue(_playbackId, Request, CurrentPlaylistIndex);
        QueueUpdated?.Invoke(Request);
    }

    public void EndSession()
    {
        if (_disposed) return;
        Reset();
        SessionEnded?.Invoke();
    }

    public void Fail(string detail)
    {
        if (_disposed) return;
        Reset();
        Failed?.Invoke(detail);
    }

    public void Seek(double positionSeconds, bool exact = true)
    {
        if (_disposed) return;
        SeekRequested?.Invoke(positionSeconds, exact);
    }

    #endregion

    #region Content sidecars (SponsorBlock / resume / engagement / playlist)

    public bool TryResume()
    {
        if (_disposed || ResumePrompt != ResumePromptMode.Resume || ResumePosition <= TimeSpan.Zero)
            return false;

        Seek(ResumePosition.TotalSeconds);
        DismissResumePrompt();
        return true;
    }

    public bool TryRestart()
    {
        if (_disposed || ResumePrompt != ResumePromptMode.Restart)
            return false;

        Seek(0);
        DismissResumePrompt();
        return true;
    }

    public void DismissResumePrompt()
    {
        if (_disposed || ResumePrompt == ResumePromptMode.None) return;
        ResumePrompt = ResumePromptMode.None;
        ResumePosition = TimeSpan.Zero;
        ResumePromptChanged?.Invoke(ResumePromptMode.None, TimeSpan.Zero);
    }

    public bool TrySkipManualSegment()
    {
        if (_disposed) return false;
        var prefs = _preferences.GetPreferences();
        if (!PlayerSponsorBlockState.ManualSponsorBlockSkipEnabled(prefs)) return false;

        var segment = ActiveManualSegment ??
                      (LastPlaybackState is { } st
                          ? PlayerSponsorBlockState.FindSponsorBlockSegmentAt(SponsorBlockSegments, st.Position)
                          : null);

        if (segment is null) return false;

        Seek(segment.End.TotalSeconds);
        DismissSponsorBlockPrompt();
        return true;
    }

    public void DismissSponsorBlockPrompt()
    {
        if (_disposed || ActiveManualSegment is null) return;
        ActiveManualSegment = null;
        SponsorBlockPromptChanged?.Invoke(null);
    }

    public async Task<bool> SubmitVoteAsync(VideoVote vote, CancellationToken cancellationToken = default)
    {
        if (_disposed || CurrentVideo is not { } video || !CanVote) return false;

        var removeVote = RatingState == (vote == VideoVote.Like ? YouTubeRatingState.Like : YouTubeRatingState.Dislike);
        var version = _loadVersion;

        bool succeeded;
        try
        {
            succeeded = removeVote
                ? await _youtubeRating.RemoveVoteAsync(video.Id, vote, cancellationToken).ConfigureAwait(false)
                : await _youtubeRating.SubmitVoteAsync(video.Id, vote, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to submit vote {Vote}", vote);
            return false;
        }

        if (!succeeded || _disposed || version != _loadVersion ||
            !string.Equals(CurrentVideo?.Id, video.Id, StringComparison.Ordinal))
            return succeeded;

        RatingState = removeVote
            ? YouTubeRatingState.None
            : vote == VideoVote.Like
                ? YouTubeRatingState.Like
                : YouTubeRatingState.Dislike;

        RatingStateChanged?.Invoke(RatingState);
        FetchVideoDetailsAsync(video.Id, version, true, CancellationToken.None).FireAndForget(Logger);
        if (RydEnabled)
            FetchDislikesAsync(video.Id, version, CancellationToken.None).FireAndForget(Logger);

        return true;
    }

    public void SubmitVote(VideoVote vote)
    {
        if (_disposed) return;
        var token = _loadCts?.Token ?? CancellationToken.None;
        SubmitVoteAsync(vote, token).FireAndForget(Logger);
    }

    private void LoadVideo(VideoSummary video)
    {
        CancelVideoLoads();

        var version = ++_loadVersion;
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        _handledResumeForCurrentVideo = false;
        _youtubePlaybackProgress = video.PlaybackProgress;
        _playbackProgressLoaded = video.PlaybackProgress is { HasResumePosition: true } or { IsCompleted: true };
        ResumePrompt = ResumePromptMode.None;
        ResumePosition = TimeSpan.Zero;
        ResumePromptChanged?.Invoke(ResumePromptMode.None, TimeSpan.Zero);

        ActiveManualSegment = null;
        _previousManualSegment = null;
        _hadSeek = false;
        _wasPaused = false;
        _autoSkippedSegmentIds.Clear();
        SponsorBlockSegments = [];
        SponsorBlockSegmentsChanged?.Invoke([]);
        SponsorBlockPromptChanged?.Invoke(null);
        Chapters = [];
        ChaptersChanged?.Invoke([]);

        Engagement = null;
        RatingState = YouTubeRatingState.None;
        EngagementChanged?.Invoke(null);
        RatingStateChanged?.Invoke(YouTubeRatingState.None);
        if (!PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
        {
            _playbackProgressLoaded = true;
            return;
        }

        if (!_playbackProgressLoaded)
            FetchPlaybackProgressAsync(video.Id, version, cts.Token).FireAndForget(Logger);

        var prefs = _preferences.GetPreferences();
        _sponsorBlockConfigurationKey = PlayerSponsorBlockState.GetSponsorBlockConfigurationKey(prefs);

        if (prefs.SponsorBlockAutoSkipEnabled || prefs.SponsorBlockSegmentDisplayEnabled)
        {
            var categories = prefs.SponsorBlockCategories
                .Where(SponsorBlockCategories.All.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (categories.Length > 0)
            {
                if (!string.IsNullOrWhiteSpace(video.LocalFilePath) &&
                    _library?.TryGetPlayableEntry(video.Id) is { SponsorBlockSegments.Length: > 0 } localEntry)
                {
                    var categorySet = categories.ToHashSet(StringComparer.Ordinal);
                    var cached = localEntry.SponsorBlockSegments
                        .Where(s => categorySet.Contains(s.Category))
                        .ToArray();
                    if (cached.Length > 0)
                    {
                        SponsorBlockSegments = cached;
                        SponsorBlockSegmentsChanged?.Invoke(cached);
                    }
                }

                FetchSponsorBlockAsync(video.Id, categories, version, cts.Token).FireAndForget(Logger);
            }
        }

        FetchVideoDetailsAsync(video.Id, version, false, cts.Token).FireAndForget(Logger);
        if (prefs.RydEnabled)
            FetchDislikesAsync(video.Id, version, cts.Token).FireAndForget(Logger);
        FetchRatingAsync(video.Id, version, cts.Token).FireAndForget(Logger);
    }

    private async Task FetchPlaybackProgressAsync(
        string videoId,
        long version,
        CancellationToken cancellationToken)
    {
        YouTubePlaybackProgress? progress;
        try
        {
            progress = await _playbackProgress.GetAsync(videoId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Unable to load YouTube playback progress");
            progress = null;
        }

        if (_disposed || cancellationToken.IsCancellationRequested || version != _loadVersion ||
            !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
            return;

        _youtubePlaybackProgress = progress ?? _youtubePlaybackProgress;
        _playbackProgressLoaded = true;
        if (LastPlaybackState is { HasMedia: true } state &&
            string.Equals(_lastPlaybackVideoId, videoId, StringComparison.Ordinal))
            EvaluateResume(state);
    }

    private void EvaluateResume(LibMpvPlaybackState state)
    {
        if (_handledResumeForCurrentVideo || !_playbackProgressLoaded || state.Duration <= TimeSpan.Zero) return;

        _handledResumeForCurrentVideo = true;

        var prefs = _preferences.GetPreferences();
        var promptState = PlayerResumeState.GetResumePromptState(
            _youtubePlaybackProgress,
            state.Duration,
            prefs.ResumePlaybackAutomatically,
            prefs.ResumePlaybackOnDemand,
            out var resumePos);

        // The engine already rejects null/completed/zero positions, but it has no
        // near-end epsilon: without this, AutoResume would seek seconds before the
        // credits and raise a bogus Restart prompt. Only prompt (and seek) when the
        // saved position is genuinely mid-video; otherwise continue silently.
        if (promptState != ResumePromptState.None &&
            !IsMeaningfulResumePosition(_youtubePlaybackProgress, resumePos, state.Duration))
            promptState = ResumePromptState.None;

        switch (promptState)
        {
            case ResumePromptState.AutoResume:
                Seek(resumePos.TotalSeconds);
                ResumePrompt = ResumePromptMode.Restart;
                ResumePosition = TimeSpan.Zero;
                ResumePromptChanged?.Invoke(ResumePromptMode.Restart, TimeSpan.Zero);
                break;
            case ResumePromptState.ManualResume:
                ResumePrompt = ResumePromptMode.Resume;
                ResumePosition = resumePos;
                ResumePromptChanged?.Invoke(ResumePromptMode.Resume, resumePos);
                break;
            case ResumePromptState.None:
            default:
                ResumePrompt = ResumePromptMode.None;
                ResumePosition = TimeSpan.Zero;
                break;
        }
    }

    private static bool IsMeaningfulResumePosition(
        YouTubePlaybackProgress? progress,
        TimeSpan position,
        TimeSpan duration)
    {
        if (progress is { IsCompleted: true }) return false;
        if (duration <= TimeSpan.Zero) return false;
        if (position < TimeSpan.FromSeconds(MinimumResumeSeconds)) return false;
        var endEpsilon = TimeSpan.FromSeconds(Math.Min(ResumeEndEpsilonSeconds, duration.TotalSeconds * 0.1));
        return position < duration - endEpsilon;
    }

    private void EvaluateSponsorBlock(LibMpvPlaybackState state)
    {
        if (CurrentVideo is null) return;

        if (SponsorBlockSegments.Count == 0 && _previousManualSegment is null)
        {
            _hadSeek = false;
            _wasPaused = state.IsPaused;
            return;
        }

        if (LastPlaybackState is { } prev &&
            string.Equals(_lastPlaybackVideoId, CurrentVideo.Id, StringComparison.Ordinal) &&
            Math.Abs((state.Position - prev.Position).TotalSeconds) > 1)
            _hadSeek = true;

        var prefs = _preferences.GetPreferences();

        if (PlayerSponsorBlockState.ShouldAutoSkip(
                state.Position,
                SponsorBlockSegments,
                state.IsPaused,
                prefs.SponsorBlockAutoSkipEnabled,
                _autoSkippedSegmentIds,
                out var skipSegment))
        {
            Seek(skipSegment.End.TotalSeconds);
            SponsorBlockAutoSkipped?.Invoke(skipSegment);
        }

        var candidate = PlayerSponsorBlockState.ManualSponsorBlockSkipEnabled(prefs)
            ? PlayerSponsorBlockState.FindSponsorBlockSegmentAt(SponsorBlockSegments, state.Position)
            : null;
        var shouldShow = PlayerSponsorBlockState.ShouldShowManualPrompt(
            _previousManualSegment,
            candidate,
            state.IsPaused,
            _wasPaused,
            _hadSeek);

        _previousManualSegment = candidate;
        _hadSeek = false;
        _wasPaused = state.IsPaused;

        if (shouldShow)
        {
            ActiveManualSegment = candidate;
            SponsorBlockPromptChanged?.Invoke(candidate);
        }
        else if (candidate is null)
        {
            DismissSponsorBlockPrompt();
        }
    }

    private async Task FetchSponsorBlockAsync(
        string videoId,
        IReadOnlyCollection<string> categories,
        long version,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SponsorBlockSegment> segments;
        try
        {
            segments = await _sponsorBlock.GetSegmentsAsync(videoId, categories, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load SponsorBlock segments");
            return;
        }

        if (_disposed || cancellationToken.IsCancellationRequested || version != _loadVersion ||
            !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
            return;

        if (segments.Count == 0 && SponsorBlockSegments.Count > 0 &&
            !string.IsNullOrWhiteSpace(CurrentVideo?.LocalFilePath))
            return;

        SponsorBlockSegments = segments;
        SponsorBlockSegmentsChanged?.Invoke(segments);

        if (LastPlaybackState is { } state && string.Equals(_lastPlaybackVideoId, videoId, StringComparison.Ordinal))
            EvaluateSponsorBlock(state);
    }

    private async Task FetchVideoDetailsAsync(
        string videoId,
        long version,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (_mediaResolver is null) return;

        YouTubeVideoDetailsResult result;
        try
        {
            result = await _mediaResolver.GetVideoDetailsAsync(videoId, forceRefresh, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Unable to load video details from YoutubeAPI");
            return;
        }

        if (_disposed || cancellationToken.IsCancellationRequested || version != _loadVersion ||
            CurrentVideo is not { } current ||
            !string.Equals(current.Id, videoId, StringComparison.Ordinal))
            return;

        if (!result.IsSuccess || result.Details is not { } details) return;

        var enriched = current.WithDetails(details);
        if (!ReferenceEquals(enriched, current))
        {
            CurrentVideo = enriched;
            var request = Request;
            var index = CurrentPlaylistIndex;
            if (request is not null &&
                index >= 0 &&
                index < request.Videos.Length &&
                string.Equals(request.Videos[index].Id, videoId, StringComparison.Ordinal))
            {
                var updatedRequest = request with { Videos = request.Videos.SetItem(index, enriched) };
                Request = updatedRequest;
                if (_playbackId != 0)
                    _coordinator.UpdateActivePlaybackQueue(_playbackId, updatedRequest, index);
                if (LastPlaybackState is { HasMedia: true } lastState)
                    _desktopMedia?.UpdatePlayback(updatedRequest, lastState);
            }
        }

        VideoMetadataUpdated?.Invoke(enriched, details);

        MergeEngagement(details.LikeCount, true, null, false);

        LibMpvChapter[] chapters;
        if (details.Chapters is { Count: > 0 } apiChapters)
        {
            chapters = apiChapters
                .Select(static c => new LibMpvChapter(c.Start, c.Title))
                .ToArray();
        }
        else
        {
            var parsedChapters = YouTubeChapterParser.ParseFromDescription(details.Description);
            chapters = parsedChapters
                .Select(static c => new LibMpvChapter(c.Start, c.Title))
                .ToArray();
        }

        if (chapters.Length > 0)
        {
            Chapters = chapters;
            ChaptersChanged?.Invoke(chapters);
        }
    }

    private async Task FetchDislikesAsync(string videoId, long version, CancellationToken cancellationToken)
    {
        VideoEngagement? engagement;
        try
        {
            engagement = await _videoEngagement.GetEngagementAsync(videoId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Unable to load dislike engagement");
            return;
        }

        if (_disposed || cancellationToken.IsCancellationRequested || !RydEnabled || version != _loadVersion ||
            !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
            return;

        MergeEngagement(null, false, engagement?.Dislikes, true);
    }

    private void MergeEngagement(long? likes, bool hasLikes, long? dislikes, bool hasDislikes)
    {
        var current = Engagement;
        var nextLikes = hasLikes ? likes : current?.Likes;
        var nextDislikes = hasDislikes ? dislikes : current?.Dislikes;
        var next = nextLikes is null && nextDislikes is null
            ? null
            : new VideoEngagement(nextLikes, nextDislikes);
        Engagement = next;
        EngagementChanged?.Invoke(next);
    }

    private async Task FetchRatingAsync(string videoId, long version, CancellationToken cancellationToken)
    {
        YouTubeRatingState rating;
        try
        {
            rating = await _youtubeRating.GetRatingStateAsync(videoId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Unable to load rating");
            return;
        }

        if (_disposed || cancellationToken.IsCancellationRequested || version != _loadVersion ||
            !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
            return;

        RatingState = rating;
        RatingStateChanged?.Invoke(rating);
    }

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        if (_disposed) return;

        if (preferences is { ResumePlaybackAutomatically: false, ResumePlaybackOnDemand: false }) DismissResumePrompt();

        if (preferences.RydEnabled != RydEnabled)
        {
            RydEnabled = preferences.RydEnabled;
            if (!RydEnabled)
            {
                MergeEngagement(null, false, null, true);
                RydEnabledChanged?.Invoke(false);
            }
            else
            {
                RydEnabledChanged?.Invoke(true);
                if (CurrentVideo is { } video &&
                    PlaybackRequest.LooksLikeYouTubeVideoId(video.Id) &&
                    _loadCts is { } engagementCts)
                    FetchDislikesAsync(video.Id, _loadVersion, engagementCts.Token).FireAndForget(Logger);
            }
        }

        var newKey = PlayerSponsorBlockState.GetSponsorBlockConfigurationKey(preferences);
        if (newKey == _sponsorBlockConfigurationKey) return;
        _sponsorBlockConfigurationKey = newKey;

        if (preferences is { SponsorBlockAutoSkipEnabled: false, SponsorBlockSegmentDisplayEnabled: false })
        {
            SponsorBlockSegments = [];
            ActiveManualSegment = null;
            _previousManualSegment = null;
            SponsorBlockSegmentsChanged?.Invoke([]);
            SponsorBlockPromptChanged?.Invoke(null);
            return;
        }

        if (CurrentVideo is null || !PlaybackRequest.LooksLikeYouTubeVideoId(CurrentVideo.Id)) return;
        var categories = preferences.SponsorBlockCategories
            .Where(SponsorBlockCategories.All.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (categories.Length > 0 && _loadCts is { } cts)
            FetchSponsorBlockAsync(CurrentVideo.Id, categories, _loadVersion, cts.Token).FireAndForget(Logger);
    }

    #endregion

    #region Session infrastructure: load lifecycle and resource release

    private void CancelVideoLoads()
    {
        _loadVersion++;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private void Reset()
    {
        CancelVideoLoads();
        ReleaseResources();
        Request = null;
        CurrentVideo = null;
        CurrentPlaylistIndex = -1;
        HasMedia = false;
        LastPlaybackState = null;
        _lastPlaybackVideoId = null;
        Engagement = null;
        RatingState = YouTubeRatingState.None;
        SponsorBlockSegments = [];
        Chapters = [];
        ActiveManualSegment = null;
        _previousManualSegment = null;
        _autoSkippedSegmentIds.Clear();
        ResumePrompt = ResumePromptMode.None;
        ResumePosition = TimeSpan.Zero;
        _youtubePlaybackProgress = null;
        _playbackProgressLoaded = false;
        _handledResumeForCurrentVideo = false;
    }

    private void ReleaseResources()
    {
        if (_playbackId != 0)
        {
            _coordinator.CompleteActivePlayback(_playbackId);
            _playbackId = 0;
        }

        _cookieFile?.Dispose();
        _cookieFile = null;
        _desktopMedia?.ClearPlayback();
    }

    #endregion
}