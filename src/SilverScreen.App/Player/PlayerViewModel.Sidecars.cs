using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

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

        if (!TrySkipManualSegment(out var skipped))
            return false;

        EmitOsd(_osdState.ProcessSkippedSegment(
            PlayerSponsorBlockState.GetSponsorBlockCategoryLabel(skipped!.Category)));
        return true;
    }

    public bool TryResume()
    {
        if (_disposed || Prompt.ResumeMode != ResumePromptMode.Resume || Prompt.ResumePosition <= TimeSpan.Zero)
            return false;

        var pos = Prompt.ResumePosition.TotalSeconds;
        DismissResumePrompt();
        SeekAbsolute(pos, true);
        return true;
    }

    public bool TryRestart()
    {
        if (_disposed || Prompt.ResumeMode != ResumePromptMode.Restart)
            return false;

        DismissResumePrompt();
        SeekAbsolute(0, true);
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

    private bool TrySkipManualSegment(out SponsorBlockSegment? skipped)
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
        SeekAbsolute(segment.End.TotalSeconds, true);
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

            FetchVideoDetailsAsync(video.Id, version, true, CancellationToken.None)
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
        var isPlayingLocal = localEntry is not null && !_forceOnlineVideo;
        ApplyQualityTracks([], _activeQuality, localEntry, isPlayingLocal);

        if (!PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
        {
            _playbackProgressLoaded = true;
            VideoDetails = PlayerVideoDetailsState.Empty;
            return;
        }

        if (localEntry is not null)
        {
            VideoDetails = new PlayerVideoDetailsState(null, !IsOfflineMode, null);
            LoadBundleMetadataAndContinueAsync(video.Id, localEntry, isPlayingLocal, prefs, version, cts.Token)
                .FireAndForget(Logger);
            return;
        }

        if (IsOfflineMode)
        {
            _playbackProgressLoaded = true;
            VideoDetails = PlayerVideoDetailsState.Empty;
            return;
        }

        VideoDetails = new PlayerVideoDetailsState(null, true, null);
        StartOnlineSidecars(video.Id, null, false, prefs, hasCachedDetails: false, hasCachedSponsorBlock: false,
            version, cts.Token);
    }

    private async Task LoadBundleMetadataAndContinueAsync(
        string videoId,
        LibraryEntry localEntry,
        bool isPlayingLocal,
        AppPreferences prefs,
        long version,
        CancellationToken ct)
    {
        LibraryBundleMetadata? bundleMeta = null;
        if (_dependencies.Library is not null)
        {
            try
            {
                bundleMeta = await _dependencies.Library.LoadMetadataAsync(videoId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Logger.Debug(ex, "Failed to load bundle metadata for {VideoId}", videoId); }
        }

        Dispatch(() =>
        {
            if (!IsSidecarCurrent(videoId, version, ct))
                return;

            var hasCachedDetails = false;
            if (bundleMeta?.Details is { } cachedDetails)
            {
                hasCachedDetails = true;
                ApplyVideoDetailsResult(videoId, false, new YouTubeVideoDetailsResult(cachedDetails, true, string.Empty));
            }
            else if (IsOfflineMode)
            {
                VideoDetails = PlayerVideoDetailsState.Empty;
            }

            var hasCachedSb = false;
            if ((prefs.SponsorBlockAutoSkipEnabled || prefs.SponsorBlockSegmentDisplayEnabled) &&
                bundleMeta?.SponsorBlockSegments is { Length: > 0 } cachedSb)
            {
                var activeCategories = GetActiveSponsorBlockCategories(prefs);
                var set = activeCategories.ToHashSet(StringComparer.Ordinal);
                var filtered = cachedSb.Where(s => set.Contains(s.Category)).ToArray();
                if (filtered.Length > 0)
                {
                    SponsorBlockSegments = filtered;
                    hasCachedSb = true;
                }
            }

            if (localEntry.LocalProgress is { } localProgress && !_playbackProgressLoaded)
            {
                _youtubePlaybackProgress = localProgress.ToYouTubePlaybackProgress();
                _playbackProgressLoaded = true;
                if (HasMedia && string.Equals(_lastPlaybackVideoId, videoId, StringComparison.Ordinal))
                    EvaluateResume(PlaybackState);
            }

            if (IsOfflineMode)
            {
                _playbackProgressLoaded = true;
                return;
            }

            StartOnlineSidecars(videoId, localEntry, isPlayingLocal, prefs, hasCachedDetails, hasCachedSb, version, ct);
        });
    }

    private void StartOnlineSidecars(
        string videoId,
        LibraryEntry? localEntry,
        bool isPlayingLocal,
        AppPreferences prefs,
        bool hasCachedDetails,
        bool hasCachedSponsorBlock,
        long version,
        CancellationToken ct)
    {
        if (!_playbackProgressLoaded)
            FetchPlaybackProgressAsync(videoId, version, ct).FireAndForget(Logger);

        _sponsorBlockConfigKey = PlayerSponsorBlockState.GetSponsorBlockConfigurationKey(prefs);
        if (!hasCachedSponsorBlock && (prefs.SponsorBlockAutoSkipEnabled || prefs.SponsorBlockSegmentDisplayEnabled))
        {
            var categories = GetActiveSponsorBlockCategories(prefs);
            if (categories.Length > 0)
                FetchSponsorBlockAsync(videoId, categories, version, ct).FireAndForget(Logger);
        }

        if (!hasCachedDetails)
            FetchVideoDetailsAsync(videoId, version, false, ct).FireAndForget(Logger);

        FetchAvailableOnlineTracksAsync(videoId, _activeQuality, localEntry, isPlayingLocal, version, ct)
            .FireAndForget(Logger);

        if (prefs.RydEnabled)
            FetchDislikesAsync(videoId, version, ct).FireAndForget(Logger);
        FetchRatingAsync(videoId, version, ct).FireAndForget(Logger);
    }

    private Task FetchAvailableOnlineTracksAsync(
        string videoId,
        string targetQuality,
        LibraryEntry? localEntry,
        bool isPlayingLocal,
        long version,
        CancellationToken ct)
    {
        return FetchSidecarAsync(
            videoId,
            version,
            ct,
            async () =>
            {
                var available = await _dependencies.MediaResolver.GetAvailableTracksAsync(videoId, ct)
                    .ConfigureAwait(false);
                if (available is not null)
                    return available;

                var qualities = await _dependencies.MediaResolver.GetQualityTracksAsync(videoId, ct)
                    .ConfigureAwait(false);
                return new AvailableVideoTracks(qualities, [], []);
            },
            available =>
            {
                _currentAvailableOnlineTracks = available;
                ApplyQualityTracks(available.Qualities, targetQuality, localEntry, isPlayingLocal);
                SubtitleTracks = MergeTrackListsWithOfflineAnnotations(PlaybackState.SubtitleTracks);
                AudioTracks = MergeAudioTracksWithOfflineAnnotations(PlaybackState.AudioTracks);
            },
            "Failed to fetch available tracks");
    }

    private string ResolveInitialQualityForVideo(VideoSummary video)
    {
        var configured = _dependencies.Preferences.GetPreferences().Quality.ToPersistedString();
        var localEntry = _dependencies.Library?.TryGetPlayableEntry(video.Id);
        if (localEntry is null || _dependencies.Library is null)
            return configured;

        var preferredLocal = localEntry.GetPreferredVideoTrack(_dependencies.Library.LibraryDirectory, configured);
        if (preferredLocal is not null)
            return preferredLocal.QualityLabel;

        return localEntry.HasAudio ? "Audio" : configured;
    }

    private void OnOfflineModeChanged(object? sender, OfflineModeChangedEventArgs e)
    {
        Dispatch(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(IsOfflineMode));
            Engagement = Engagement with { CanVote = CanVote };

            if (e.IsOfflineMode)
            {
                CancelSidecarLoads();
                if (IsCommentsOpen)
                    SetCommentsOpen(false);
                _currentAvailableOnlineTracks = null;
            }

            if (CurrentVideo is { } video)
            {
                var localEntry = _dependencies.Library?.TryGetPlayableEntry(video.Id);
                ApplyQualityTracks(
                    e.IsOfflineMode ? [] : _currentAvailableOnlineTracks?.Qualities ?? [],
                    _activeQuality,
                    localEntry,
                    localEntry is not null && !_forceOnlineVideo);
                SubtitleTracks = MergeTrackListsWithOfflineAnnotations(PlaybackState.SubtitleTracks);
                AudioTracks = MergeAudioTracksWithOfflineAnnotations(PlaybackState.AudioTracks);
                if (!e.IsOfflineMode)
                    LoadSidecarsForVideo(video);
            }
        });
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        Dispatch(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(CurrentLibraryEntry));
            OnPropertyChanged(nameof(IsCurrentVideoInLibrary));

            if (CurrentVideo is { } video)
            {
                var localEntry = _dependencies.Library?.TryGetPlayableEntry(video.Id);
                ApplyQualityTracks(
                    IsOfflineMode ? [] : _currentAvailableOnlineTracks?.Qualities ?? [],
                    _activeQuality,
                    localEntry,
                    localEntry is not null && !_forceOnlineVideo);
                SubtitleTracks = MergeTrackListsWithOfflineAnnotations(PlaybackState.SubtitleTracks);
                AudioTracks = MergeAudioTracksWithOfflineAnnotations(PlaybackState.AudioTracks);
            }
        });
    }

    private void SaveCurrentLocalProgress(bool force)
    {
        if (_disposed || _dependencies.Library is null || CurrentVideo is not { } video)
            return;

        if (!_dependencies.Library.ContainsPlayable(video.Id))
            return;

        var duration = PlaybackState.Duration > TimeSpan.Zero ? PlaybackState.Duration : video.Duration;
        if (duration <= TimeSpan.Zero)
            return;

        var now = DateTimeOffset.UtcNow;
        if (!force && now - _lastLocalProgressSavedAt < TimeSpan.FromSeconds(5))
            return;

        _lastLocalProgressSavedAt = now;
        var isCompleted = IsEnded || (duration > TimeSpan.Zero && PlaybackState.Position >= duration - TimeSpan.FromSeconds(10));
        var progress = new LocalPlaybackProgress(PlaybackState.Position, duration, isCompleted, now);
        _dependencies.Library.SaveLocalProgressAsync(video.Id, progress).FireAndForget(Logger);
    }

    private IReadOnlyList<MpvSubtitleTrack> MergeTrackListsWithOfflineAnnotations(
        IReadOnlyList<MpvSubtitleTrack> engineTracks)
    {
        var localEntry = CurrentLibraryEntry;
        var localKeys = localEntry is not null && _dependencies.Library is not null
            ? localEntry.SubtitleTracks
                .Where(s => s.IsAvailable(_dependencies.Library.LibraryDirectory))
                .Select(static s => s.CanonicalKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var result = new List<MpvSubtitleTrack>(engineTracks.Count + (_currentAvailableOnlineTracks?.Subtitles.Count ?? 0));
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in engineTracks)
        {
            var isAuto = t.IsAutoGenerated || t.Label.Contains("auto-generated", StringComparison.OrdinalIgnoreCase);
            var key = LibrarySubtitleTrack.BuildCanonicalKey(t.Language, isAuto);
            seenKeys.Add(key);
            var isOffline = localKeys?.Contains(key) == true;
            result.Add(t with { IsOffline = isOffline, IsAutoGenerated = isAuto });
        }

        if (!IsOfflineMode && _currentAvailableOnlineTracks is { Subtitles.Count: > 0 } online)
        {
            long syntheticId = -100000;
            foreach (var sub in online.Subtitles)
            {
                var key = LibrarySubtitleTrack.BuildCanonicalKey(sub.LanguageCode, sub.IsAutoGenerated);
                if (seenKeys.Contains(key))
                    continue;
                seenKeys.Add(key);
                result.Add(new MpvSubtitleTrack(
                    syntheticId--,
                    sub.LanguageCode,
                    sub.DisplayName,
                    IsSelected: false,
                    IsOffline: localKeys?.Contains(key) == true,
                    IsAutoGenerated: sub.IsAutoGenerated,
                    IsLoadedInEngine: false));
            }
        }

        return result;
    }

    private IReadOnlyList<MpvAudioTrack> MergeAudioTracksWithOfflineAnnotations(
        IReadOnlyList<MpvAudioTrack> engineTracks)
    {
        var localEntry = CurrentLibraryEntry;
        var localKeys = localEntry is not null && _dependencies.Library is not null
            ? localEntry.AudioTracks
                .Where(a => a.IsAvailable(_dependencies.Library.LibraryDirectory))
                .Select(static a => a.CanonicalKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var result = new List<MpvAudioTrack>(engineTracks.Count + (_currentAvailableOnlineTracks?.AudioTracks.Count ?? 0));
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in engineTracks)
        {
            var key = LibraryAudioTrack.BuildCanonicalKey(t.TrackId, t.Language, t.IsAutoDubbed);
            seenKeys.Add(key);
            var isOffline = localKeys?.Contains(key) == true;
            result.Add(t with { IsOffline = isOffline });
        }

        if (!IsOfflineMode && _currentAvailableOnlineTracks is { AudioTracks.Count: > 0 } online)
        {
            long syntheticId = -100000;
            foreach (var audio in online.AudioTracks)
            {
                var key = LibraryAudioTrack.BuildCanonicalKey(audio.TrackId, audio.LanguageCode, audio.IsAutoDubbed);
                if (seenKeys.Contains(key))
                    continue;
                seenKeys.Add(key);
                result.Add(new MpvAudioTrack(
                    syntheticId--,
                    audio.TrackId,
                    audio.LanguageCode,
                    audio.DisplayName,
                    IsSelected: false,
                    IsDefault: audio.IsDefault,
                    IsAutoDubbed: audio.IsAutoDubbed,
                    IsOffline: localKeys?.Contains(key) == true,
                    IsLoadedInEngine: false));
            }
        }

        return result;
    }

    private Task FetchPlaybackProgressAsync(string videoId, long version, CancellationToken ct)
    {
        return FetchSidecarAsync(
            videoId,
            version,
            ct,
            () => _dependencies.PlaybackProgress.GetAsync(videoId, ct),
            progress =>
            {
                _youtubePlaybackProgress = progress ?? _youtubePlaybackProgress;
                _playbackProgressLoaded = true;
                if (HasMedia && string.Equals(_lastPlaybackVideoId, videoId, StringComparison.Ordinal))
                    EvaluateResume(PlaybackState);
            },
            "Unable to load YouTube playback progress",
            () =>
            {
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
                SeekAbsolute(resumePos.TotalSeconds, true);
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
            SeekAbsolute(skipSegment.End.TotalSeconds, true);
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

    private Task FetchSponsorBlockAsync(
        string videoId,
        IReadOnlyCollection<string> categories,
        long version,
        CancellationToken ct)
    {
        return FetchSidecarAsync(
            videoId,
            version,
            ct,
            () => _dependencies.SponsorBlock.GetSegmentsAsync(videoId, categories, ct),
            segments =>
            {
                if (segments.Count == 0 && SponsorBlockSegments.Count > 0 &&
                    !string.IsNullOrWhiteSpace(CurrentVideo?.LocalFilePath))
                    return;

                SponsorBlockSegments = segments;
                if (HasMedia && string.Equals(_lastPlaybackVideoId, videoId, StringComparison.Ordinal))
                    EvaluateSponsorBlock(PlaybackState, PlaybackState.Position);
            },
            "Failed to load SponsorBlock segments",
            logWarning: true);
    }

    private Task FetchVideoDetailsAsync(string videoId, long version, bool forceRefresh, CancellationToken ct)
    {
        return FetchSidecarAsync(
            videoId,
            version,
            ct,
            () => _dependencies.MediaResolver.GetVideoDetailsAsync(videoId, forceRefresh, ct),
            result => ApplyVideoDetailsResult(videoId, forceRefresh, result),
            "Unable to load video details from YoutubeAPI",
            () => ApplyVideoDetailsResult(
                videoId, forceRefresh,
                new YouTubeVideoDetailsResult(null, false, "Video details could not be loaded.")));
    }

    private void ApplyVideoDetailsResult(string videoId, bool forceRefresh, YouTubeVideoDetailsResult result)
    {
        if (CurrentVideo is not { } current)
            return;

        if (!result.IsSuccess || result.Details is not { } details)
        {
            if (!forceRefresh)
                VideoDetails = new PlayerVideoDetailsState(
                    null,
                    false,
                    string.IsNullOrWhiteSpace(result.StatusMessage)
                        ? "Video details could not be loaded."
                        : result.StatusMessage);
            return;
        }

        VideoDetails = new PlayerVideoDetailsState(details, false, null);
        ReplayHeatmap = details.ReplayHeatmap ?? [];
        ApplyLiveVideoDetails(details);

        var enriched = current.WithDetails(details);
        if (!ReferenceEquals(enriched, current))
        {
            CurrentVideo = enriched;
            if (Request is { } request &&
                CurrentPlaylistIndex >= 0 &&
                CurrentPlaylistIndex < request.Videos.Length &&
                string.Equals(request.Videos[CurrentPlaylistIndex].Id, videoId, StringComparison.Ordinal))
                UpdateActiveRequest(
                    request with { Videos = request.Videos.SetItem(CurrentPlaylistIndex, enriched) },
                    CurrentPlaylistIndex,
                    true);
        }

        MergeEngagement(details.LikeCount, true, null, false);

        var chapters = details.Chapters is { Count: > 0 } apiChapters
            ? apiChapters.Select(static c => new MpvChapter(c.Start, c.Title)).ToArray()
            : YouTubeChapterParser.ParseFromDescription(details.Description)
                .Select(static c => new MpvChapter(c.Start, c.Title))
                .ToArray();

        if (chapters.Length <= 0) return;
        _apiChapters = chapters;
        UpdateEffectiveChapters();
    }

    private Task FetchQualityTracksAsync(
        string videoId,
        string targetQuality,
        LibraryEntry? localEntry,
        bool isPlayingLocal,
        long version,
        CancellationToken ct)
    {
        return FetchSidecarAsync(
            videoId,
            version,
            ct,
            () => _dependencies.MediaResolver.GetQualityTracksAsync(videoId, ct),
            tracks => ApplyQualityTracks(tracks, targetQuality, localEntry, isPlayingLocal),
            "Failed to fetch quality tracks");
    }

    private Task FetchDislikesAsync(string videoId, long version, CancellationToken ct)
    {
        return FetchSidecarAsync(
            videoId,
            version,
            ct,
            () => _dependencies.VideoEngagement.GetEngagementAsync(videoId, ct),
            engagement =>
            {
                if (Engagement.RydEnabled)
                    MergeEngagement(null, false, engagement?.Dislikes, true);
            },
            "Unable to load dislike engagement");
    }

    private Task FetchRatingAsync(string videoId, long version, CancellationToken ct)
    {
        return FetchSidecarAsync(
            videoId,
            version,
            ct,
            () => _dependencies.YouTubeRating.GetRatingStateAsync(videoId, ct),
            rating => Engagement = Engagement with { RatingState = rating, CanVote = CanVote },
            "Unable to load rating");
    }

    private async Task FetchSidecarAsync<T>(
        string videoId,
        long version,
        CancellationToken ct,
        Func<Task<T>> fetchAsync,
        Action<T> applyOnUi,
        string errorLogMessage,
        Action? onErrorOnUi = null,
        bool logWarning = false)
    {
        T value;
        try
        {
            value = await fetchAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (logWarning)
                Logger.Warning(ex, errorLogMessage);
            else
                Logger.Debug(ex, errorLogMessage);

            if (onErrorOnUi is not null)
                Dispatch(() =>
                {
                    if (IsSidecarCurrent(videoId, version, ct))
                        onErrorOnUi();
                });
            return;
        }

        Dispatch(() =>
        {
            if (IsSidecarCurrent(videoId, version, ct))
                applyOnUi(value);
        });
    }

    private bool IsSidecarCurrent(string videoId, long version, CancellationToken ct)
    {
        return !_disposed && !ct.IsCancellationRequested && version == _sidecarVersion &&
               string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal);
    }

    private void ApplyQualityTracks(
        IReadOnlyList<string> tracks,
        string targetQuality,
        LibraryEntry? localEntry,
        bool isPlayingLocal)
    {
        var options = new List<QualityOption>();
        var libraryDir = _dependencies.Library?.LibraryDirectory;
        var downloadedQualities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (localEntry is not null && !string.IsNullOrWhiteSpace(libraryDir))
        {
            foreach (var v in localEntry.VideoTracks)
            {
                if (v.IsAvailable(libraryDir))
                    downloadedQualities[v.QualityLabel] = v.Height;
            }
        }

        if (IsOfflineMode)
        {
            foreach (var q in downloadedQualities.OrderByDescending(static kv => kv.Value).Select(static kv => kv.Key))
                options.Add(new QualityOption(q, q, true));

            if (localEntry is not null && !string.IsNullOrWhiteSpace(libraryDir) &&
                localEntry.AudioTracks.Any(a => a.IsAvailable(libraryDir)))
                options.Add(new QualityOption("Audio", "Audio", true));

            if (options.Count == 0)
                options.Add(new QualityOption("Best", "Best", true));
        }
        else if (localEntry is not null)
        {
            // Merge online and offline qualities cleanly with zero duplicates!
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasOnlineTracks = tracks.Count > 0;
            if (hasOnlineTracks)
                options.Add(new QualityOption("Best", "Best", false));

            foreach (var q in tracks)
            {
                if (!seen.Add(q)) continue;
                var isDownloaded = downloadedQualities.ContainsKey(q);
                options.Add(new QualityOption(q, q, isDownloaded));
            }

            foreach (var q in downloadedQualities.OrderByDescending(static kv => kv.Value).Select(static kv => kv.Key))
            {
                if (seen.Add(q))
                    options.Add(new QualityOption(q, q, true));
            }

            if (!string.IsNullOrWhiteSpace(libraryDir) &&
                localEntry.AudioTracks.Any(a => a.IsAvailable(libraryDir)))
                options.Add(new QualityOption("Audio", "Audio", true));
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

        var selectedIdx = FindQualityOptionIndex(options, targetQuality, isPlayingLocal);
        if (selectedIdx < 0)
            selectedIdx = options.FindIndex(o => string.Equals(o.Quality, targetQuality, StringComparison.OrdinalIgnoreCase));
        if (selectedIdx < 0 && isPlayingLocal)
            selectedIdx = options.FindIndex(static o => o.IsOffline);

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
        return
        [
            .. prefs.SponsorBlockCategories
                .Where(SponsorBlockCategories.All.Contains)
                .Distinct(StringComparer.Ordinal)
        ];
    }
}