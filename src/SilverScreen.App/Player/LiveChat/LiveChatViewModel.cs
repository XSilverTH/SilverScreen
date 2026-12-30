using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using SilverScreen.Core.Player.Live;

namespace SilverScreen.Player.LiveChat;

public sealed partial class LiveChatViewModel : ObservableObject, IDisposable
{
    private const int MaxVisibleMessages = 300;
    private const int MaxTickerItems = 8;
    private static readonly ILogger Logger = Log.ForContext<LiveChatViewModel>();

    private readonly ILiveChatService? _chatService;
    private readonly Action<Action> _dispatch;
    private readonly Queue<LiveChatItem> _replayBuffer = new();
    private ILiveChatSession? _activeSession;
    private TimeSpan _currentPosition;
    private bool _disposed;
    private string? _offlineArchivePath;

    private CancellationTokenSource? _sessionCts;
    private long _sessionVersion;
    private string? _videoId;

    public LiveChatViewModel(ILiveChatService? chatService, Action<Action> dispatch)
    {
        _chatService = chatService;
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
    }

    public ObservableCollection<LiveChatItem> Messages { get; } = [];
    public ObservableCollection<LiveChatItem> SuperChatTicker { get; } = [];

    public LiveChatFeedMode FeedMode
    {
        get;
        private set => SetProperty(ref field, value);
    } = LiveChatFeedMode.TopChat;

    public bool IsReplay
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsLoading
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsConnected
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool CanSendMessages
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsSending
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public int SlowModeSeconds
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public LiveChatPinnedBannerItem? PinnedBanner
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public LiveChatPollItem? ActivePoll
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string? ErrorMessage
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelCurrentSession();
    }

    public event Action<LiveChatItem>? MessageAppended;
    public event Action? MessagesReset;

    public void AttachVideo(
        string? videoId,
        bool isReplay,
        string? offlineArchivePath = null,
        TimeSpan? initialOffset = null)
    {
        if (_disposed) return;

        if (string.IsNullOrWhiteSpace(videoId))
        {
            Disconnect();
            return;
        }

        if (string.Equals(_videoId, videoId, StringComparison.Ordinal) &&
            IsReplay == isReplay &&
            string.Equals(_offlineArchivePath, offlineArchivePath, StringComparison.Ordinal) &&
            (_activeSession is not null || IsLoading))
            return;

        _videoId = videoId;
        _offlineArchivePath = offlineArchivePath;
        IsReplay = isReplay;
        _currentPosition = initialOffset ?? TimeSpan.Zero;

        RestartConnection(isReplay ? _currentPosition : null);
    }

    public void SetFeedMode(LiveChatFeedMode mode)
    {
        if (_disposed || FeedMode == mode)
            return;

        FeedMode = mode;
        if (!string.IsNullOrWhiteSpace(_videoId))
            RestartConnection(IsReplay ? _currentPosition : null);
    }

    public void UpdatePlaybackPosition(TimeSpan position)
    {
        if (_disposed) return;
        _currentPosition = position;

        if (!IsReplay || _replayBuffer.Count == 0)
            return;

        FlushReplayBuffer(position);
    }

    public void OnPlaybackSeek(TimeSpan newPosition)
    {
        if (_disposed || !IsReplay || string.IsNullOrWhiteSpace(_videoId))
            return;

        _currentPosition = newPosition;
        RestartConnection(newPosition);
    }

    public async Task<bool> SendMessageAsync(string message)
    {
        if (_disposed || IsSending || !CanSendMessages || _activeSession is null)
            return false;

        var trimmed = message?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        IsSending = true;
        try
        {
            var sent = await _activeSession.SendMessageAsync(trimmed, _sessionCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(false);

            _dispatch(() =>
            {
                if (_disposed) return;
                IsSending = false;
                if (sent is not null)
                    ApplyChatItem(sent);
            });
            return true;
        }
        catch (OperationCanceledException)
        {
            _dispatch(() => IsSending = false);
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to send live chat message for {VideoId}", _videoId);
            _dispatch(() => IsSending = false);
            return false;
        }
    }

    public void Disconnect()
    {
        CancelCurrentSession();
        _videoId = null;
        _offlineArchivePath = null;
        ClearState();
    }

    private void RestartConnection(TimeSpan? replayStartOffset)
    {
        CancelCurrentSession();
        ClearState();

        if (_chatService is null || string.IsNullOrWhiteSpace(_videoId))
            return;

        var videoId = _videoId;
        var mode = FeedMode;
        var offlinePath = _offlineArchivePath;
        var isReplay = IsReplay;
        var version = ++_sessionVersion;
        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        var token = cts.Token;

        IsLoading = true;
        ErrorMessage = null;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(offlinePath) && File.Exists(offlinePath))
                {
                    _dispatch(() =>
                    {
                        if (_disposed || version != _sessionVersion) return;
                        IsLoading = false;
                        IsConnected = true;
                        CanSendMessages = false;
                    });

                    await foreach (var item in _chatService
                                       .ReadArchivedReplayAsync(offlinePath, replayStartOffset, token)
                                       .ConfigureAwait(false))
                    {
                        if (token.IsCancellationRequested || version != _sessionVersion)
                            break;
                        EnqueueOrApply(item, version, true);
                    }

                    return;
                }

                var session = await _chatService
                    .ConnectAsync(videoId, mode, replayStartOffset, token)
                    .ConfigureAwait(false);

                if (token.IsCancellationRequested || version != _sessionVersion)
                {
                    session.Dispose();
                    return;
                }

                _activeSession = session;
                _dispatch(() =>
                {
                    if (_disposed || version != _sessionVersion) return;
                    IsLoading = false;
                    IsConnected = true;
                    IsReplay = session.IsReplay;
                    CanSendMessages = session.CanSendMessages && !session.IsReplay;
                });

                await foreach (var item in session.ReadEventsAsync(token).ConfigureAwait(false))
                {
                    if (token.IsCancellationRequested || version != _sessionVersion)
                        break;
                    EnqueueOrApply(item, version, session.IsReplay);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Live chat session failed for {VideoId}", videoId);
                _dispatch(() =>
                {
                    if (_disposed || version != _sessionVersion) return;
                    IsLoading = false;
                    IsConnected = false;
                    CanSendMessages = false;
                    ErrorMessage = "Chat unavailable";
                });
            }
        }, CancellationToken.None);
    }

    private void EnqueueOrApply(LiveChatItem item, long version, bool isReplay)
    {
        _dispatch(() =>
        {
            if (_disposed || version != _sessionVersion)
                return;

            if (isReplay && item.VideoOffset is { } offset && offset > _currentPosition + TimeSpan.FromSeconds(1))
            {
                _replayBuffer.Enqueue(item);
                return;
            }

            ApplyChatItem(item);
        });
    }

    private void FlushReplayBuffer(TimeSpan position)
    {
        var horizon = position + TimeSpan.FromMilliseconds(500);
        while (_replayBuffer.Count > 0)
        {
            var next = _replayBuffer.Peek();
            if (next.VideoOffset is { } offset && offset > horizon)
                break;

            _replayBuffer.Dequeue();
            ApplyChatItem(next);
        }
    }

    internal void ApplyChatItem(LiveChatItem item)
    {
        switch (item)
        {
            case LiveChatPinnedBannerItem pinned:
                PinnedBanner = pinned;
                return;

            case LiveChatBannerClearedItem cleared:
                if (PinnedBanner is not null &&
                    (string.IsNullOrEmpty(cleared.TargetBannerId) ||
                     string.Equals(PinnedBanner.BannerId, cleared.TargetBannerId, StringComparison.Ordinal)))
                    PinnedBanner = null;
                return;

            case LiveChatPollItem poll:
                ActivePoll = poll.IsClosed ? null : poll;
                return;

            case LiveChatPollClosedItem:
                ActivePoll = null;
                return;

            case LiveChatDeletedItem deleted:
                RemoveById(deleted.TargetMessageId);
                return;

            case LiveChatAuthorClearedItem authorCleared:
                RemoveByAuthor(authorCleared.TargetChannelId);
                return;

            case LiveChatModeChangeItem modeChange:
                ParseSlowMode(modeChange.Text);
                AppendMessage(modeChange);
                return;

            case LiveChatSuperChatItem or LiveChatSuperStickerItem or LiveChatMembershipItem { IsMilestone: true }:
                AddToTicker(item);
                AppendMessage(item);
                return;

            default:
                AppendMessage(item);
                return;
        }
    }

    private void AppendMessage(LiveChatItem item)
    {
        if (!string.IsNullOrEmpty(item.Id) &&
            Messages.Any(m => string.Equals(m.Id, item.Id, StringComparison.Ordinal)))
            return;

        Messages.Add(item);
        while (Messages.Count > MaxVisibleMessages)
            Messages.RemoveAt(0);

        MessageAppended?.Invoke(item);
    }

    private void AddToTicker(LiveChatItem item)
    {
        SuperChatTicker.Insert(0, item);
        while (SuperChatTicker.Count > MaxTickerItems)
            SuperChatTicker.RemoveAt(SuperChatTicker.Count - 1);
    }

    private void RemoveById(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        for (var i = Messages.Count - 1; i >= 0; i--)
            if (string.Equals(Messages[i].Id, targetId, StringComparison.Ordinal))
            {
                Messages.RemoveAt(i);
                MessagesReset?.Invoke();
                return;
            }
    }

    private void RemoveByAuthor(string? channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return;
        var removed = false;
        for (var i = Messages.Count - 1; i >= 0; i--)
        {
            var itemChannel = Messages[i] switch
            {
                LiveChatMessageItem m => m.Author.ChannelId,
                LiveChatSuperChatItem sc => sc.Author.ChannelId,
                LiveChatSuperStickerItem ss => ss.Author.ChannelId,
                LiveChatMembershipItem mem => mem.Author.ChannelId,
                _ => null
            };
            if (string.Equals(itemChannel, channelId, StringComparison.Ordinal))
            {
                Messages.RemoveAt(i);
                removed = true;
            }
        }

        if (removed)
            MessagesReset?.Invoke();
    }

    private void ParseSlowMode(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Contains("slow mode", StringComparison.OrdinalIgnoreCase))
        {
            if (text.Contains("off", StringComparison.OrdinalIgnoreCase))
            {
                SlowModeSeconds = 0;
                return;
            }

            var match = SlowModeDigitsRegex().Match(text);
            if (match.Success && int.TryParse(match.Groups[1].ValueSpan, out var secs))
                SlowModeSeconds = Math.Clamp(secs, 0, 300);
        }
    }

    private void ClearState()
    {
        _replayBuffer.Clear();
        Messages.Clear();
        SuperChatTicker.Clear();
        PinnedBanner = null;
        ActivePoll = null;
        SlowModeSeconds = 0;
        IsLoading = false;
        IsConnected = false;
        CanSendMessages = false;
        IsSending = false;
        ErrorMessage = null;
        MessagesReset?.Invoke();
    }

    private void CancelCurrentSession()
    {
        _sessionVersion++;
        if (_sessionCts is not null)
        {
            try
            {
                _sessionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _sessionCts.Dispose();
            _sessionCts = null;
        }

        if (_activeSession is not null)
        {
            try
            {
                _activeSession.Dispose();
            }
            catch
            {
            }

            _activeSession = null;
        }
    }

    [GeneratedRegex(@"(\d+)\s*s", RegexOptions.IgnoreCase)]
    private static partial Regex SlowModeDigitsRegex();
}