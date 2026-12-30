using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Queue;

namespace SilverScreen.Queue;

public sealed record QueuePresentationState(
    IReadOnlyList<QueueItem> Items,
    TimeSpan TotalDuration,
    bool IsLaunching,
    int CurrentPlayingIndex = -1)
{
    public bool IsVisible => Items.Count > 0;
    public bool CanPlay => IsVisible && !IsLaunching;
}

public sealed class QueueViewModel : ObservableObject, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<QueueViewModel>();
    private readonly IPlaybackService _playback;
    private readonly IQueueService _queue;
    private int _currentPlayingIndex = -1;
    private bool _disposed;
    private bool _isLaunching;
    private QueuePresentationState _state;

    public QueueViewModel(IQueueService queue, IPlaybackService playback)
    {
        _queue = queue;
        _playback = playback;
        _state = Snapshot();
        _queue.Changed += OnQueueChanged;
    }

    public Action<int>? TrackJumpRequested { get; set; }

    public QueuePresentationState State
    {
        get => _state;
        private set
        {
            _state = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsVisible));
            OnPropertyChanged(nameof(CanPlay));
            StateChanged?.Invoke(this, value);
        }
    }

    public bool IsVisible => State.IsVisible;
    public bool CanPlay => State.CanPlay;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Changed -= OnQueueChanged;
    }

    public event EventHandler<QueuePresentationState>? StateChanged;
    public event Action<string>? PlayFailed;

    public IReadOnlyList<VideoSummary> GetQueuedVideos()
    {
        return [.. _queue.Items.Select(static item => item.Video)];
    }

    public void Move(Guid itemId, int destinationIndex)
    {
        _queue.Move(itemId, destinationIndex);
    }

    public void Remove(Guid itemId)
    {
        _queue.Remove(itemId);
    }

    public void Clear()
    {
        _queue.Clear();
    }

    public void SetCurrentPlayingIndex(int index)
    {
        if (_disposed || _currentPlayingIndex == index) return;
        _currentPlayingIndex = index;
        State = Snapshot();
    }

    public void PlayItem(Guid itemId, int index)
    {
        if (TrackJumpRequested is not null)
        {
            TrackJumpRequested(index);
            return;
        }

        Move(itemId, 0);
        PlayAllAndNotifyAsync().FireAndForget(Logger);
    }

    public async Task PlayAllAndNotifyAsync()
    {
        var error = await PlayAllAsync().ConfigureAwait(false);
        if (!string.IsNullOrEmpty(error))
            PlayFailed?.Invoke(error);
    }

    public async Task<string?> PlayAllAsync()
    {
        if (_disposed || _isLaunching || _queue.Items.Count == 0)
            return null;

        _isLaunching = true;
        State = Snapshot();
        var videos = _queue.Items.Select(static item => item.Video).ToImmutableArray();

        try
        {
            var result = await _playback.PlayAsync(new PlaybackRequest(videos, IsQueuePlayback: true))
                .ConfigureAwait(false);
            if (PlaybackResult.IsSuccessStatus(result)) return null;
            Logger.Warning("Playback failed for queue items: {Result}", result);
            return result;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to start playback for queue items");
            return "Could not start playback from the queue. Try again.";
        }
        finally
        {
            if (!_disposed)
            {
                _isLaunching = false;
                State = Snapshot();
            }
        }
    }

    private QueuePresentationState Snapshot()
    {
        return new QueuePresentationState([.. _queue.Items], _queue.TotalDuration, _isLaunching, _currentPlayingIndex);
    }

    private void OnQueueChanged(object? sender, EventArgs eventArgs)
    {
        if (!_disposed) State = Snapshot();
    }
}