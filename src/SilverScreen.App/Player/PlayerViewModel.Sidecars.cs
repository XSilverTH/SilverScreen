using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Player.Prompts;

namespace SilverScreen.Player;

public sealed partial class PlayerViewModel
{
    private const double MinimumResumeSeconds = 5;
    private const double ResumeEndEpsilonSeconds = 10;

    private static readonly string[] DefaultQualities =
    [
        .. VideoQualities.All
            .Where(static q => q == VideoQuality.Best || q.GetTargetHeight() is <= 1080)
            .Select(static q => q.ToPersistedString())
    ];

    // --- Prompts (Resume / Restart / SponsorBlock) ---

    public bool ExecuteResumeOrSkip()
    {
        if (TryResume())
        {
            EmitOsd(_osdState.ProcessResumed());
            return true;
        }

        if (TrySkipManualSegment(out var skipped))
        {
            EmitOsd(_osdState.ProcessSkippedSegment(
                PlayerSponsorBlockState.GetSponsorBlockCategoryLabel(skipped!.Category)));
            return true;
        }

        return false;
    }

    public bool TryResume()
    {
        if (_disposed || Prompt.ResumeMode != ResumePromptMode.Resume || Prompt.ResumePosition <= TimeSpan.Zero)
            return false;

        var pos = Prompt.ResumePosition.TotalSeconds;
        DismissResumePrompt();
        SeekAbsolute(pos, exact: true, showOsd: false);
        return true;
    }

    public bool TryRestart()
    {
        if (_disposed || Prompt.ResumeMode != ResumePromptMode.Restart)
            return false;

        DismissResumePrompt();
        SeekAbsolute(0, exact: true, showOsd: false);
        return true;
    }

    public void DismissResumePrompt()
    {
        if (_disposed || Prompt.ResumeMode == ResumePromptMode.None) return;
        Prompt = Prompt with { ResumeMode = ResumePromptMode.None, ResumePosition = TimeSpan.Zero };
    }

    public bool TrySkipManualSegment()
    {
        return TrySkipManualSegment(out _);
    }

    public bool TrySkipManualSegment(out SponsorBlockSegment? skipped)
    {
        skipped = null;
        if (_disposed) return false;

        var prefs = _dependencies.Preferences.GetPreferences();
        if (!PlayerSponsorBlockState.ManualSponsorBlockSkipEnabled(prefs))
            return false;

        var segment = Prompt.ManualSkipSegment ??
                      (HasMedia
                          ? PlayerSponsorBlockState.FindSponsorBlockSegmentAt(SponsorBlockSegments,
                              PlaybackState.Position)
                          : null);
        if (segment is null) return false;

        skipped = segment;
        DismissSponsorBlockPrompt();
        SeekAbsolute(segment.End.TotalSeconds, exact: true, showOsd: false);
        return true;
    }

    public void DismissSponsorBlockPrompt()
    {
        if (_disposed || Prompt.ManualSkipSegment is null) return;
        Prompt = Prompt with { ManualSkipSegment = null };
    }

    // --- Engagement & Voting ---

    public void SubmitVote(VideoVote vote)
    {
        if (_disposed) return;
        var token = _sidecarCts?.Token ?? CancellationToken.None;
        SubmitVoteAsync(vote, token).FireAndForget(Logger);
    }

    public async Task<bool> SubmitVoteAsync(VideoVote vote, CancellationToken cancellationToken = default)
    {
        if (_disposed || CurrentVideo is not { } video || !CanVote || _isVoting)
            return false;

        var previousEngagement = Engagement;
        var previousRating = previousEngagement.RatingState;
        var removeVote = previousRating ==
                         (vote == VideoVote.Like ? YouTubeRatingState.Like : YouTubeRatingState.Dislike);
        var nextRating = removeVote
            ? YouTubeRatingState.None
            : vote == VideoVote.Like
                ? YouTubeRatingState.Like
                : YouTubeRatingState.Dislike;

        var optimisticLikes = previousEngagement.Engagement?.Likes;
        if (optimisticLikes is { } likes)
        {
            if (previousRating == YouTubeRatingState.Like && nextRating != YouTubeRatingState.Like)
                optimisticLikes = Math.Max(0, likes - 1);
            else if (previousRating != YouTubeRatingState.Like && nextRating == YouTubeRatingState.Like)
                optimisticLikes = likes + 1;
        }

        var optimisticEng = optimisticLikes is null && previousEngagement.Engagement?.Dislikes is null
            ? previousEngagement.Engagement
            : new VideoEngagement(optimisticLikes, previousEngagement.Engagement?.Dislikes);

        var version = _sidecarVersion;
        _isVoting = true;
        Engagement = previousEngagement with { RatingState = nextRating, Engagement = optimisticEng };

        bool succeeded;
        try
        {
            succeeded = removeVote
                ? await _dependencies.YouTubeRating.RemoveVoteAsync(video.Id, vote, cancellationToken)
                    .ConfigureAwait(false)
                : await _dependencies.YouTubeRating.SubmitVoteAsync(video.Id, vote, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Dispatch(() =>
            {
                _isVoting = false;
                if (_disposed || version != _sidecarVersion ||
                    !string.Equals(CurrentVideo?.Id, video.Id, StringComparison.Ordinal))
                    return;

                Engagement = Engagement with
                {
                    RatingState = previousRating,
                    Engagement = previousEngagement.Engagement
                };
            });
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to submit vote {Vote}", vote);
            succeeded = false;
        }

        Dispatch(() =>
        {
            _isVoting = false;
            if (_disposed || version != _sidecarVersion ||
                !string.Equals(CurrentVideo?.Id, video.Id, StringComparison.Ordinal))
                return;

            if (!succeeded)
            {
                Engagement = Engagement with
                {
                    RatingState = previousRating,
                    Engagement = previousEngagement.Engagement
                };
                _dependencies.Notifications?.ShowToast(removeVote
                    ? "Could not remove rating."
                    : vote == VideoVote.Like
                        ? "Could not like video."
                        : "Could not dislike video.");
                return;
            }

            FetchVideoDetailsAsync(video.Id, version, forceRefresh: true, CancellationToken.None)
                .FireAndForget(Logger);
            if (Engagement.RydEnabled)
                FetchDislikesAsync(video.Id, version, CancellationToken.None).FireAndForget(Logger);
        });

        return succeeded;
    }

    // --- Sidecar Loading & Evaluation ---

    private void LoadSidecarsForVideo(VideoSummary video)
    {
        CancelSidecarLoads();
        var version = ++_sidecarVersion;
        var cts = new CancellationTokenSource();
        _sidecarCts = cts;

        var prefs = _dependencies.Preferences.GetPreferences();
        _handledResumeForCurrentVideo = false;
        _youtubePlaybackProgress = video.PlaybackProgress;
        _playbackProgressLoaded = video.PlaybackProgress is { HasResumePosition: true } or { IsCompleted: true };
        _previousManualSegment = null;
        _hadSeek = false;
        _wasPaused = false;
        _autoSkippedSegmentIds.Clear();

        Prompt = PlayerPromptState.None;
        SponsorBlockSegments = [];
        ReplayHeatmap = [];
        _apiChapters = [];
        UpdateEffectiveChapters();
        Engagement = new PlayerEngagementState(null, YouTubeRatingState.None, CanVote, prefs.RydEnabled);

        var localEntry = _dependencies.Library?.TryGetPlayableEntry(video.Id);
        var isPlayingLocal = !string.IsNullOrWhiteSpace(video.LocalFilePath);
        ApplyQualityTracks([], _activeQuality, localEntry, isPlayingLocal);

        if (!PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
        {
            _playbackProgressLoaded = true;
            VideoDetails = PlayerVideoDetailsState.Empty;
            return;
        }

        VideoDetails = new PlayerVideoDetailsState(null, IsLoading: true, Error: null);

        if (!_playbackProgressLoaded)
            FetchPlaybackProgressAsync(video.Id, version, cts.Token).FireAndForget(Logger);

        _sponsorBlockConfigKey = PlayerSponsorBlockState.GetSponsorBlockConfigurationKey(prefs);
        if (prefs.SponsorBlockAutoSkipEnabled || prefs.SponsorBlockSegmentDisplayEnabled)
        {
            var categories = GetActiveSponsorBlockCategories(prefs);
            if (categories.Length > 0)
            {
                if (isPlayingLocal && localEntry is { SponsorBlockSegments.Length: > 0 })
                {
                    var set = categories.ToHashSet(StringComparer.Ordinal);
                    var cached = localEntry.SponsorBlockSegments
                        .Where(s => set.Contains(s.Category))
                        .ToArray();
                    if (cached.Length > 0)
                        SponsorBlockSegments = cached;
                }

                FetchSponsorBlockAsync(video.Id, categories, version, cts.Token).FireAndForget(Logger);
            }
        }

        FetchVideoDetailsAsync(video.Id, version, forceRefresh: false, cts.Token).FireAndForget(Logger);
        FetchQualityTracksAsync(video.Id, _activeQuality, localEntry, isPlayingLocal, version, cts.Token)
            .FireAndForget(Logger);
        if (prefs.RydEnabled)
            FetchDislikesAsync(video.Id, version, cts.Token).FireAndForget(Logger);
        FetchRatingAsync(video.Id, version, cts.Token).FireAndForget(Logger);
    }

    private async Task FetchPlaybackProgressAsync(string videoId, long version, CancellationToken ct)
    {
        YouTubePlaybackProgress? progress;
        try
        {
            progress = await _dependencies.PlaybackProgress.GetAsync(videoId, ct).ConfigureAwait(false);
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

        Dispatch(() =>
        {
            if (_disposed || ct.IsCancellationRequested || version != _sidecarVersion ||
                !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
                return;

            _youtubePlaybackProgress = progress ?? _youtubePlaybackProgress;
            _playbackProgressLoaded = true;
            if (HasMedia && string.Equals(_lastPlaybackVideoId, videoId, StringComparison.Ordinal))
                EvaluateResume(PlaybackState);
        });
    }

    private void EvaluateResume(MpvState state)
    {
        if (_handledResumeForCurrentVideo || !_playbackProgressLoaded || state.Duration <= TimeSpan.Zero)
            return;

        _handledResumeForCurrentVideo = true;
        var prefs = _dependencies.Preferences.GetPreferences();
        var promptState = PlayerResumeState.GetResumePromptState(
            _youtubePlaybackProgress,
            state.Duration,
            prefs.ResumePlaybackAutomatically,
            prefs.ResumePlaybackOnDemand,
            out var resumePos);

        if (promptState != ResumePromptState.None &&
            !IsMeaningfulResumePosition(_youtubePlaybackProgress, resumePos, state.Duration))
            promptState = ResumePromptState.None;

        switch (promptState)
        {
            case ResumePromptState.AutoResume:
                SeekAbsolute(resumePos.TotalSeconds, exact: true, showOsd: false);
                Prompt = Prompt with { ResumeMode = ResumePromptMode.Restart, ResumePosition = TimeSpan.Zero };
                break;
            case ResumePromptState.ManualResume:
                Prompt = Prompt with { ResumeMode = ResumePromptMode.Resume, ResumePosition = resumePos };
                break;
            default:
                Prompt = Prompt with { ResumeMode = ResumePromptMode.None, ResumePosition = TimeSpan.Zero };
                break;
        }
    }

    private void EvaluateSponsorBlock(MpvState state, TimeSpan previousPosition)
    {
        if (CurrentVideo is null) return;

        if (SponsorBlockSegments.Count == 0 && _previousManualSegment is null)
        {
            _hadSeek = false;
            _wasPaused = state.IsPaused;
            return;
        }

        if (string.Equals(_lastPlaybackVideoId, CurrentVideo.Id, StringComparison.Ordinal) &&
            Math.Abs((state.Position - previousPosition).TotalSeconds) > 1)
            _hadSeek = true;

        var prefs = _dependencies.Preferences.GetPreferences();
        if (PlayerSponsorBlockState.ShouldAutoSkip(
                state.Position,
                SponsorBlockSegments,
                state.IsPaused,
                prefs.SponsorBlockAutoSkipEnabled,
                _autoSkippedSegmentIds,
                out var skipSegment))
        {
            SeekAbsolute(skipSegment.End.TotalSeconds, exact: true, showOsd: false);
            EmitOsd(_osdState.ProcessSkippedSegment(
                PlayerSponsorBlockState.GetSponsorBlockCategoryLabel(skipSegment.Category)));
        }

        var candidate = PlayerSponsorBlockState.ManualSponsorBlockSkipEnabled(prefs)
            ? PlayerSponsorBlockState.FindSponsorBlockSegmentAt(SponsorBlockSegments, state.Position)
            : null;
        var shouldShow = PlayerSponsorBlockState.ShouldShowManualPrompt(
            _previousManualSegment, candidate, state.IsPaused, _wasPaused, _hadSeek);

        _previousManualSegment = candidate;
        _hadSeek = false;
        _wasPaused = state.IsPaused;

        if (shouldShow)
            Prompt = Prompt with { ManualSkipSegment = candidate };
        else if (candidate is null)
            DismissSponsorBlockPrompt();
    }

    private async Task FetchSponsorBlockAsync(
        string videoId,
        IReadOnlyCollection<string> categories,
        long version,
        CancellationToken ct)
    {
        IReadOnlyList<SponsorBlockSegment> segments;
        try
        {
            segments = await _dependencies.SponsorBlock.GetSegmentsAsync(videoId, categories, ct)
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

        Dispatch(() =>
        {
            if (_disposed || ct.IsCancellationRequested || version != _sidecarVersion ||
                !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
                return;

            if (segments.Count == 0 && SponsorBlockSegments.Count > 0 &&
                !string.IsNullOrWhiteSpace(CurrentVideo?.LocalFilePath))
                return;

            SponsorBlockSegments = segments;
            if (HasMedia && string.Equals(_lastPlaybackVideoId, videoId, StringComparison.Ordinal))
                EvaluateSponsorBlock(PlaybackState, PlaybackState.Position);
        });
    }

    private async Task FetchVideoDetailsAsync(string videoId, long version, bool forceRefresh, CancellationToken ct)
    {
        YouTubeVideoDetailsResult result;
        try
        {
            result = await _dependencies.MediaResolver.GetVideoDetailsAsync(videoId, forceRefresh, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Unable to load video details from YoutubeAPI");
            result = new YouTubeVideoDetailsResult(null, false, "Video details could not be loaded.");
        }

        Dispatch(() =>
        {
            if (_disposed || ct.IsCancellationRequested || version != _sidecarVersion ||
                CurrentVideo is not { } current ||
                !string.Equals(current.Id, videoId, StringComparison.Ordinal))
                return;

            if (!result.IsSuccess || result.Details is not { } details)
            {
                if (!forceRefresh)
                    VideoDetails = new PlayerVideoDetailsState(
                        null,
                        IsLoading: false,
                        Error: string.IsNullOrWhiteSpace(result.StatusMessage)
                            ? "Video details could not be loaded."
                            : result.StatusMessage);
                return;
            }

            VideoDetails = new PlayerVideoDetailsState(details, IsLoading: false, Error: null);
            ReplayHeatmap = details.ReplayHeatmap ?? [];

            var enriched = current.WithDetails(details);
            if (!ReferenceEquals(enriched, current))
            {
                CurrentVideo = enriched;
                if (Request is { } request &&
                    CurrentPlaylistIndex >= 0 &&
                    CurrentPlaylistIndex < request.Videos.Length &&
                    string.Equals(request.Videos[CurrentPlaylistIndex].Id, videoId, StringComparison.Ordinal))
                {
                    var updatedRequest = request with { Videos = request.Videos.SetItem(CurrentPlaylistIndex, enriched) };
                    Request = updatedRequest;
                    _lastRequest = updatedRequest;
                    ReplaceQueueSilently(updatedRequest.Videos);
                    if (_playbackId != 0)
                        _dependencies.PlaybackCoordinator.UpdateActivePlaybackQueue(
                            _playbackId, updatedRequest, CurrentPlaylistIndex);
                    if (HasMedia)
                        _desktopMedia?.UpdatePlayback(updatedRequest, CurrentPlaylistIndex, PlaybackState);
                }
            }

            MergeEngagement(details.LikeCount, hasLikes: true, dislikes: null, hasDislikes: false);

            var chapters = details.Chapters is { Count: > 0 } apiChapters
                ? apiChapters.Select(static c => new MpvChapter(c.Start, c.Title)).ToArray()
                : YouTubeChapterParser.ParseFromDescription(details.Description)
                    .Select(static c => new MpvChapter(c.Start, c.Title))
                    .ToArray();

            if (chapters.Length > 0)
            {
                _apiChapters = chapters;
                UpdateEffectiveChapters();
            }
        });
    }

    private async Task FetchQualityTracksAsync(
        string videoId,
        string targetQuality,
        LibraryEntry? localEntry,
        bool isPlayingLocal,
        long version,
        CancellationToken ct)
    {
        IReadOnlyList<string> tracks;
        try
        {
            tracks = await _dependencies.MediaResolver.GetQualityTracksAsync(videoId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to fetch quality tracks");
            return;
        }

        Dispatch(() =>
        {
            if (_disposed || ct.IsCancellationRequested || version != _sidecarVersion ||
                !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
                return;

            ApplyQualityTracks(tracks, targetQuality, localEntry, isPlayingLocal);
        });
    }

    private async Task FetchDislikesAsync(string videoId, long version, CancellationToken ct)
    {
        VideoEngagement? engagement;
        try
        {
            engagement = await _dependencies.VideoEngagement.GetEngagementAsync(videoId, ct).ConfigureAwait(false);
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

        Dispatch(() =>
        {
            if (_disposed || ct.IsCancellationRequested || !Engagement.RydEnabled || version != _sidecarVersion ||
                !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
                return;

            MergeEngagement(null, hasLikes: false, engagement?.Dislikes, hasDislikes: true);
        });
    }

    private async Task FetchRatingAsync(string videoId, long version, CancellationToken ct)
    {
        YouTubeRatingState rating;
        try
        {
            rating = await _dependencies.YouTubeRating.GetRatingStateAsync(videoId, ct).ConfigureAwait(false);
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

        Dispatch(() =>
        {
            if (_disposed || ct.IsCancellationRequested || version != _sidecarVersion ||
                !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
                return;

            Engagement = Engagement with { RatingState = rating, CanVote = CanVote };
        });
    }

    private void ApplyQualityTracks(
        IReadOnlyList<string> tracks,
        string targetQuality,
        LibraryEntry? localEntry,
        bool isPlayingLocal)
    {
        var options = new List<QualityOption>();
        if (localEntry is not null)
        {
            var offlineQuality = localEntry.MediaMode == DownloadMediaMode.AudioOnly
                ? "Audio"
                : localEntry.QualityLabel;
            options.Add(new QualityOption(offlineQuality, $"{offlineQuality} (Offline)", true));

            if (tracks.Count > 0)
            {
                options.Add(new QualityOption("Best", "Best (Online)", false));
                foreach (var q in tracks)
                {
                    if (options.Any(o => !o.IsOffline && string.Equals(o.Quality, q, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    options.Add(new QualityOption(q, $"{q} (Online)", false));
                }
            }
        }
        else
        {
            options.Add(new QualityOption("Best", "Best", false));
            var list = tracks.Count > 0 ? tracks : DefaultQualities.Skip(1);
            foreach (var q in list)
            {
                if (options.Any(o => string.Equals(o.Quality, q, StringComparison.OrdinalIgnoreCase)))
                    continue;
                options.Add(new QualityOption(q, q, false));
            }
        }

        var selectedIdx = isPlayingLocal && localEntry is not null
            ? 0
            : FindQualityOptionIndex(options, targetQuality, isOffline: false);
        QualityOptions = options;
        SelectedQualityIndex = Math.Max(0, selectedIdx);
    }

    private void MergeEngagement(long? likes, bool hasLikes, long? dislikes, bool hasDislikes)
    {
        var current = Engagement.Engagement;
        var nextLikes = hasLikes ? likes : current?.Likes;
        var nextDislikes = hasDislikes ? dislikes : current?.Dislikes;
        var next = nextLikes is null && nextDislikes is null
            ? null
            : new VideoEngagement(nextLikes, nextDislikes);
        Engagement = Engagement with { Engagement = next, CanVote = CanVote };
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

    private static string[] GetActiveSponsorBlockCategories(AppPreferences prefs)
    {
        return prefs.SponsorBlockCategories
            .Where(SponsorBlockCategories.All.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}
