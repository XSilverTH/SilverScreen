using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Live;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Player;

public sealed partial class PlayerViewModel
{
    private CancellationTokenSource? _liveMetadataCts;
    private CancellationTokenSource? _liveWaitingCts;

    public PlayerLiveState Live
    {
        get;
        private set => SetProperty(ref field, value);
    } = PlayerLiveState.None;

    public LiveChatDisplayMode ChatDisplayMode
    {
        get;
        private set => SetProperty(ref field, value);
    } = LiveChatDisplayMode.Off;

    public LiveRecordingProgress? ActiveRecording
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public void SeekToLiveEdge()
    {
        if (_disposed || !HasMedia || !PlaybackState.IsLive)
            return;

        _engine.SeekToLiveEdge();
        if (IsPaused)
            _engine.SetPaused(false);
    }

    public void SetChatDisplayMode(LiveChatDisplayMode mode)
    {
        if (_disposed)
            return;

        ChatDisplayMode = mode;
    }

    public void CycleChatDisplayMode()
    {
        if (_disposed || !Live.SupportsChat)
            return;

        ChatDisplayMode = ChatDisplayMode switch
        {
            LiveChatDisplayMode.Overlay => LiveChatDisplayMode.Docked,
            LiveChatDisplayMode.Docked => LiveChatDisplayMode.Off,
            _ => LiveChatDisplayMode.Overlay
        };
    }

    public void ToggleWaitingAutoPlay()
    {
        if (_disposed || !Live.IsUpcoming)
            return;

        Live = Live with { WaitingAutoPlay = !Live.WaitingAutoPlay };
    }

    public void ToggleWaitingNotify()
    {
        if (_disposed || !Live.IsUpcoming)
            return;

        Live = Live with { WaitingNotify = !Live.WaitingNotify };
    }

    internal void InitializeLiveStateForVideo(VideoSummary video)
    {
        CancelLiveTasks();

        var isLive = video.BroadcastState == VideoBroadcastState.Live;
        var isUpcoming = video.BroadcastState == VideoBroadcastState.Upcoming;
        var isReplay = video.BroadcastState == VideoBroadcastState.Replay;

        Live = new PlayerLiveState(
            IsLive: isLive,
            IsUpcoming: isUpcoming,
            IsPremiere: video.IsPremiere,
            IsDvrEnabled: false,
            IsLowLatency: false,
            HasLiveChat: isLive || isUpcoming,
            HasLiveChatReplay: isReplay || video.HasLiveChatReplay,
            ConcurrentViewers: video.ConcurrentViewers,
            ScheduledStartTime: video.ScheduledStartTime,
            StartedAt: null,
            OfflineMessage: null,
            LiveEnded: false,
            WaitingAutoPlay: true,
            WaitingNotify: false);

        if (isLive || isUpcoming)
        {
            var defaultMode = _dependencies.Preferences.GetPreferences().DefaultLiveChatMode;
            ChatDisplayMode = defaultMode;
        }
        else
        {
            ChatDisplayMode = LiveChatDisplayMode.Off;
        }

        ActiveRecording = _dependencies.LiveRecording?.GetActiveRecording(video.Id);

        if (isLive)
            StartLiveMetadataWatcher(video.Id);
        else if (isUpcoming)
            StartWaitingForLive(video);
    }

    internal void ApplyResolvedLiveMedia(ResolvedMedia resolved)
    {
        if (!resolved.IsLive)
            return;

        var wasLive = Live.IsLive;
        Live = Live with
        {
            IsLive = true,
            IsUpcoming = false,
            IsDvrEnabled = resolved.IsDvrEnabled || Live.IsDvrEnabled,
            IsLowLatency = resolved.IsLowLatency || Live.IsLowLatency,
            HasLiveChat = true,
            LiveEnded = false
        };

        if (!wasLive)
        {
            if (ChatDisplayMode == LiveChatDisplayMode.Off)
                ChatDisplayMode = _dependencies.Preferences.GetPreferences().DefaultLiveChatMode;
            if (CurrentVideo is { } video)
                StartLiveMetadataWatcher(video.Id);
        }

        if (resolved.LiveQualityTracks.Count > 0)
            ApplyQualityTracks(resolved.LiveQualityTracks, _activeQuality, CurrentLibraryEntry, false);
    }

    internal void ApplyLiveVideoDetails(YouTubeVideoDetails details)
    {
        var isLive = details.IsLive || details.BroadcastState == VideoBroadcastState.Live;
        var isUpcoming = details.BroadcastState == VideoBroadcastState.Upcoming;
        var isReplay = details.BroadcastState == VideoBroadcastState.Replay;

        var wasLive = Live.IsLive;
        var wasUpcoming = Live.IsUpcoming;

        Live = Live with
        {
            IsLive = isLive,
            IsUpcoming = isUpcoming,
            IsPremiere = details.IsPremiere || Live.IsPremiere,
            IsDvrEnabled = details.IsDvrEnabled || Live.IsDvrEnabled,
            HasLiveChat = details.HasLiveChat || isLive || isUpcoming || Live.HasLiveChat,
            HasLiveChatReplay = details.HasLiveChatReplay || isReplay || Live.HasLiveChatReplay,
            ConcurrentViewers = details.ConcurrentViewers ?? Live.ConcurrentViewers,
            ScheduledStartTime = details.ScheduledStartTime ?? Live.ScheduledStartTime,
            StartedAt = details.StartedAt ?? Live.StartedAt,
            OfflineMessage = details.OfflineMessage ?? Live.OfflineMessage
        };

        if (isLive && !wasLive && CurrentVideo is { } liveVideo)
        {
            if (ChatDisplayMode == LiveChatDisplayMode.Off)
                ChatDisplayMode = _dependencies.Preferences.GetPreferences().DefaultLiveChatMode;
            StartLiveMetadataWatcher(liveVideo.Id);
        }
        else if (isUpcoming && !wasUpcoming && CurrentVideo is { } upcomingVideo)
        {
            CancelSourceLoad();
            _isResolvingSource = false;
            Error = null;
            Loading = PlayerLoadingState.Idle;
            if (ChatDisplayMode == LiveChatDisplayMode.Off)
                ChatDisplayMode = _dependencies.Preferences.GetPreferences().DefaultLiveChatMode;
            StartWaitingForLive(upcomingVideo);
        }
    }

    internal void OnLiveRecordingUpdated(LiveRecordingProgress progress)
    {
        Dispatch(() =>
        {
            if (_disposed || CurrentVideo is null ||
                !string.Equals(CurrentVideo.Id, progress.VideoId, StringComparison.Ordinal))
                return;

            ActiveRecording = progress.IsActive ? progress : null;
            if (!progress.IsActive && !string.IsNullOrWhiteSpace(progress.OutputPath))
                _dependencies.Notifications?.ShowToast("Recording saved");
            else if (!progress.IsActive && !string.IsNullOrWhiteSpace(progress.ErrorMessage))
                _dependencies.Notifications?.ShowToast($"Recording failed: {progress.ErrorMessage}");
        });
    }

    private void StartLiveMetadataWatcher(string videoId)
    {
        CancelLiveMetadataWatcher();
        if (_dependencies.LiveStream is null || IsOfflineMode)
            return;

        var cts = new CancellationTokenSource();
        _liveMetadataCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var update in _dependencies.LiveStream
                                   .WatchMetadataUpdatesAsync(videoId, token)
                                   .ConfigureAwait(false))
                {
                    Dispatch(() =>
                    {
                        if (_disposed || token.IsCancellationRequested ||
                            !string.Equals(CurrentVideo?.Id, videoId, StringComparison.Ordinal))
                            return;

                        Live = Live with
                        {
                            ConcurrentViewers = update.ConcurrentViewers ?? Live.ConcurrentViewers,
                            LiveEnded = update.IsLive == false || Live.LiveEnded,
                            IsLive = update.IsLive ?? Live.IsLive
                        };

                        if (update.LikeCount is { } likes)
                            MergeEngagement(likes, true, null, false);

                        if (!string.IsNullOrWhiteSpace(update.Title) &&
                            CurrentVideo is { } cv &&
                            !string.Equals(cv.Title, update.Title, StringComparison.Ordinal))
                        {
                            CurrentVideo = cv with { Title = update.Title };
                        }
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Debug(ex, "Live metadata watcher ended for {VideoId}", videoId);
            }
        }, CancellationToken.None);
    }

    private void StartWaitingForLive(VideoSummary video)
    {
        CancelLiveWaiting();
        if (_dependencies.LiveStream is null || IsOfflineMode)
            return;

        var cts = new CancellationTokenSource();
        _liveWaitingCts = cts;
        var token = cts.Token;
        var progress = new Progress<LiveStatusInfo>(status =>
        {
            Dispatch(() =>
            {
                if (_disposed || token.IsCancellationRequested ||
                    !string.Equals(CurrentVideo?.Id, video.Id, StringComparison.Ordinal))
                    return;

                Live = Live with
                {
                    ConcurrentViewers = status.ConcurrentViewers ?? Live.ConcurrentViewers,
                    ScheduledStartTime = status.ScheduledStartTime ?? Live.ScheduledStartTime,
                    OfflineMessage = status.OfflineMessage ?? Live.OfflineMessage,
                    IsPremiere = status.IsPremiere || Live.IsPremiere
                };
            });
        });

        _ = Task.Run(async () =>
        {
            try
            {
                var liveSnapshot = await _dependencies.LiveStream
                    .WaitUntilLiveAsync(video.Id, progress, token)
                    .ConfigureAwait(false);

                if (liveSnapshot is null || token.IsCancellationRequested)
                    return;

                Dispatch(() =>
                {
                    if (_disposed || token.IsCancellationRequested)
                        return;

                    if (Live.WaitingNotify)
                        _dependencies.Notifications?.ShowToast($"{video.Title} is now live");

                    if (CurrentVideo is not { } current ||
                        !string.Equals(current.Id, video.Id, StringComparison.Ordinal))
                        return;

                    var updatedVideo = current with
                    {
                        BroadcastState = VideoBroadcastState.Live,
                        ConcurrentViewers = liveSnapshot.ConcurrentViewers ?? current.ConcurrentViewers
                    };
                    CurrentVideo = updatedVideo;
                    Live = Live with
                    {
                        IsLive = true,
                        IsUpcoming = false,
                        ConcurrentViewers = liveSnapshot.ConcurrentViewers ?? Live.ConcurrentViewers,
                        StartedAt = liveSnapshot.StartedAt ?? DateTimeOffset.UtcNow
                    };

                    StartLiveMetadataWatcher(video.Id);
                    if (Live.WaitingAutoPlay)
                        StartLoadCurrentItem();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Debug(ex, "WaitUntilLive ended for {VideoId}", video.Id);
            }
        }, CancellationToken.None);
    }

    private void CancelLiveTasks()
    {
        CancelLiveMetadataWatcher();
        CancelLiveWaiting();
    }

    private void CancelLiveMetadataWatcher()
    {
        if (_liveMetadataCts is null) return;
        try { _liveMetadataCts.Cancel(); } catch (ObjectDisposedException) { }
        _liveMetadataCts.Dispose();
        _liveMetadataCts = null;
    }

    private void CancelLiveWaiting()
    {
        if (_liveWaitingCts is null) return;
        try { _liveWaitingCts.Cancel(); } catch (ObjectDisposedException) { }
        _liveWaitingCts.Dispose();
        _liveWaitingCts = null;
    }
}
