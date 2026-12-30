using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Player.Live;

public enum LiveChatFeedMode
{
    TopChat,
    LiveChat
}

public sealed record LiveStatusInfo(
    string VideoId,
    VideoBroadcastState BroadcastState,
    bool IsPremiere,
    DateTimeOffset? ScheduledStartTime,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    long? ConcurrentViewers,
    TimeSpan? SuggestedPollInterval,
    string? OfflineMessage,
    bool IsPlayable);

public sealed record LiveMetadataSnapshot(
    string VideoId,
    long? ConcurrentViewers,
    string? ViewCountText,
    long? LikeCount,
    string? Title,
    string? Description,
    bool? IsLive,
    DateTimeOffset ObservedAt);

public sealed record LiveChatAuthorBadge(
    string Label,
    string? IconType,
    string? ImageUrl,
    bool IsOwner,
    bool IsModerator,
    bool IsMember,
    bool IsVerified);

public sealed record LiveChatAuthorInfo(
    string? ChannelId,
    string Name,
    string? AvatarUrl,
    IReadOnlyList<LiveChatAuthorBadge> Badges,
    bool IsOwner,
    bool IsModerator,
    bool IsMember,
    bool IsVerified);

public sealed record LiveChatEmojiInfo(
    string EmojiId,
    string? Shortcut,
    string? AccessibilityLabel,
    bool IsCustomEmoji,
    string? ImageUrl);

public sealed record LiveChatTextRun(
    string? Text,
    LiveChatEmojiInfo? Emoji = null);

public sealed record LiveChatColorPalette(
    string? HeaderBackground = null,
    string? HeaderText = null,
    string? BodyBackground = null,
    string? BodyText = null,
    string? AuthorNameText = null,
    string? TimestampText = null);

public sealed record LiveChatPollOption(
    string Text,
    double? VoteRatio = null,
    string? VotePercentage = null,
    bool IsSelected = false);

public abstract record LiveChatItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset);

public sealed record LiveChatMessageItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    LiveChatAuthorInfo Author,
    string Message,
    IReadOnlyList<LiveChatTextRun> Runs)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatSuperChatItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    LiveChatAuthorInfo Author,
    string Message,
    IReadOnlyList<LiveChatTextRun> Runs,
    string AmountText,
    decimal? Amount,
    string? Currency,
    LiveChatColorPalette Colors)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatSuperStickerItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    LiveChatAuthorInfo Author,
    string AmountText,
    decimal? Amount,
    string? Currency,
    string? StickerUrl,
    string? StickerLabel,
    LiveChatColorPalette Colors)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatMembershipItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    LiveChatAuthorInfo Author,
    string? HeaderText,
    string? Subtext,
    string? Message,
    IReadOnlyList<LiveChatTextRun> Runs,
    bool IsMilestone)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatGiftMembershipItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    LiveChatAuthorInfo Author,
    string HeaderText,
    bool IsPurchaseAnnouncement,
    int? GiftCount)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatPinnedBannerItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string? BannerId,
    string? HeaderText,
    LiveChatItem? Content)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatBannerClearedItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string TargetBannerId)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatDeletedItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string TargetMessageId)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatAuthorClearedItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string? TargetChannelId)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatModeChangeItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string Text,
    string? Subtext)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatPollItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string? PollId,
    string Question,
    string? MetadataText,
    IReadOnlyList<LiveChatPollOption> Choices,
    bool IsClosed)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatPollClosedItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string? TargetPanelId)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public sealed record LiveChatNoticeItem(
    string? Id,
    DateTimeOffset? Timestamp,
    TimeSpan? VideoOffset,
    string Text)
    : LiveChatItem(Id, Timestamp, VideoOffset);

public interface ILiveChatSession : IDisposable
{
    string VideoId { get; }
    LiveChatFeedMode Mode { get; }
    bool IsReplay { get; }
    bool CanSendMessages { get; }
    IAsyncEnumerable<LiveChatItem> ReadEventsAsync(CancellationToken cancellationToken = default);
    Task<LiveChatMessageItem?> SendMessageAsync(string message, CancellationToken cancellationToken = default);
}

public interface ILiveStreamService
{
    Task<LiveStatusInfo?> GetStatusAsync(string videoId, CancellationToken cancellationToken = default);

    Task<LiveStatusInfo?> WaitUntilLiveAsync(
        string videoId,
        IProgress<LiveStatusInfo>? progress = null,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<LiveMetadataSnapshot> WatchMetadataUpdatesAsync(
        string videoId,
        CancellationToken cancellationToken = default);
}

public interface ILiveChatService
{
    Task<ILiveChatSession> ConnectAsync(
        string videoId,
        LiveChatFeedMode mode = LiveChatFeedMode.TopChat,
        TimeSpan? replayStartOffset = null,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<LiveChatItem> ReadArchivedReplayAsync(
        string archiveFilePath,
        TimeSpan? startOffset = null,
        CancellationToken cancellationToken = default);
}

public sealed record LiveRecordingOptions(
    bool FromStart = false,
    string Quality = "Best",
    bool AudioOnly = false,
    bool ArchiveChat = true);

public sealed record LiveRecordingProgress(
    string VideoId,
    TimeSpan RecordedDuration,
    long BytesWritten,
    int ArchivedChatMessages,
    bool IsActive,
    string? OutputPath = null,
    string? ChatArchivePath = null,
    string? ErrorMessage = null);

public interface ILiveRecordingService
{
    LiveRecordingProgress? GetActiveRecording(string videoId);
    IReadOnlyList<LiveRecordingProgress> GetActiveRecordings();
    event EventHandler<LiveRecordingProgress>? RecordingChanged;

    Task<bool> StartRecordingAsync(
        VideoSummary video,
        LiveRecordingOptions options,
        CancellationToken cancellationToken = default);

    Task StopRecordingAsync(string videoId);
}
