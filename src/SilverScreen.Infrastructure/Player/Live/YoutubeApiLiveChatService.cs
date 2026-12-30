using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using SilverScreen.Core.Player.Live;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Common;
using YoutubeAPI.Models.Live;
using YoutubeAPI.Models.ValueTypes;

namespace SilverScreen.Infrastructure.Player.Live;

public sealed partial class YoutubeApiLiveChatService(IYouTubeClientProvider clientProvider) : ILiveChatService
{
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiLiveChatService>();

    public async Task<ILiveChatSession> ConnectAsync(
        string videoId,
        LiveChatFeedMode mode = LiveChatFeedMode.TopChat,
        TimeSpan? replayStartOffset = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        var client = clientProvider.GetClient();
        var options = new LiveChatOptions
        {
            Mode = mode == LiveChatFeedMode.LiveChat ? LiveChatMode.LiveChat : LiveChatMode.TopChat,
            StartOffset = replayStartOffset
        };

        var session = await client.Live.ConnectChatAsync(VideoId.Parse(videoId), options, cancellationToken)
            .ConfigureAwait(false);
        return new WrappedLiveChatSession(session);
    }

    public async IAsyncEnumerable<LiveChatItem> ReadArchivedReplayAsync(
        string archiveFilePath,
        TimeSpan? startOffset = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archiveFilePath) || !File.Exists(archiveFilePath))
            yield break;

        await using var stream = new FileStream(archiveFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;

            if (string.IsNullOrWhiteSpace(line))
                continue;

            LiveChatEvent? evt = null;
            try
            {
                evt = JsonSerializer.Deserialize(line, ArchivedLiveChatJsonContext.Default.LiveChatEvent);
            }
            catch (JsonException ex)
            {
                Logger.Debug(ex, "Skipping malformed live chat archive line in {Path}", archiveFilePath);
            }

            if (evt is null)
                continue;

            if (startOffset is { } offset && evt.VideoOffset is { } vo && vo < offset)
                continue;

            yield return MapEvent(evt);
        }
    }

    private static LiveChatItem MapEvent(LiveChatEvent evt)
    {
        return evt switch
        {
            LiveChatTextMessage m => MapTextMessage(m),
            LiveChatSuperChat sc => new LiveChatSuperChatItem(
                sc.Id, sc.Timestamp, sc.VideoOffset, MapAuthor(sc.Author),
                sc.Message, MapRuns(sc.Runs), sc.AmountText, sc.Amount, sc.Currency, MapColors(sc.Colors)),
            LiveChatSuperSticker ss => new LiveChatSuperStickerItem(
                ss.Id, ss.Timestamp, ss.VideoOffset, MapAuthor(ss.Author),
                ss.AmountText, ss.Amount, ss.Currency, PickThumb(ss.StickerThumbnails),
                ss.StickerAccessibilityLabel, MapColors(ss.Colors)),
            LiveChatMembership mem => new LiveChatMembershipItem(
                mem.Id, mem.Timestamp, mem.VideoOffset, MapAuthor(mem.Author),
                mem.HeaderText, mem.Subtext, mem.Message, MapRuns(mem.Runs), mem.IsMilestone),
            LiveChatGiftMembership gift => new LiveChatGiftMembershipItem(
                gift.Id, gift.Timestamp, gift.VideoOffset, MapAuthor(gift.Author),
                gift.HeaderText, gift.IsPurchaseAnnouncement, gift.GiftCount),
            LiveChatPinnedMessage pin => new LiveChatPinnedBannerItem(
                pin.Id, pin.Timestamp, pin.VideoOffset, pin.BannerId, pin.HeaderText,
                pin.Content is not null ? MapEvent(pin.Content) : null),
            LiveChatBannerRemoved br => new LiveChatBannerClearedItem(
                br.Id, br.Timestamp, br.VideoOffset, br.TargetBannerId),
            LiveChatMessageDeleted del => new LiveChatDeletedItem(
                del.Id, del.Timestamp, del.VideoOffset, del.TargetMessageId),
            LiveChatAuthorMessagesDeleted adel => new LiveChatAuthorClearedItem(
                adel.Id, adel.Timestamp, adel.VideoOffset, adel.TargetChannelId?.Value ?? adel.RawChannelId),
            LiveChatModeChanged mc => new LiveChatModeChangeItem(
                mc.Id, mc.Timestamp, mc.VideoOffset, mc.Text, mc.Subtext),
            LiveChatPollUpdate poll => new LiveChatPollItem(
                poll.Id, poll.Timestamp, poll.VideoOffset, poll.PollId, poll.Question, poll.MetadataText,
                [
                    .. poll.Choices.Select(static c =>
                        new LiveChatPollOption(c.Text, c.VoteRatio, c.VotePercentage, c.IsSelected))
                ],
                poll.IsClosed),
            LiveChatPollClosed pc => new LiveChatPollClosedItem(
                pc.Id, pc.Timestamp, pc.VideoOffset, pc.TargetPanelId),
            LiveChatSystemNotice sn => new LiveChatNoticeItem(
                sn.Id, sn.Timestamp, sn.VideoOffset, sn.Text),
            _ => new LiveChatNoticeItem(evt.Id, evt.Timestamp, evt.VideoOffset, string.Empty)
        };
    }

    private static LiveChatMessageItem MapTextMessage(LiveChatTextMessage m)
    {
        return new LiveChatMessageItem(
            m.Id, m.Timestamp, m.VideoOffset, MapAuthor(m.Author), m.Message, MapRuns(m.Runs));
    }

    private static LiveChatAuthorInfo MapAuthor(LiveChatAuthor author)
    {
        return new LiveChatAuthorInfo(
            author.ChannelId?.Value,
            author.Name,
            PickThumb(author.Thumbnails),
            [
                .. author.Badges.Select(static b => new LiveChatAuthorBadge(
                    b.Label, b.IconType, PickThumb(b.Thumbnails),
                    b.IsOwner, b.IsModerator, b.IsMember, b.IsVerified))
            ],
            author.IsOwner,
            author.IsModerator,
            author.IsMember,
            author.IsVerified);
    }

    private static LiveChatTextRun[] MapRuns(IReadOnlyList<LiveChatMessageRun> runs)
    {
        return
        [
            .. runs.Select(static r => new LiveChatTextRun(
                r.Text,
                r.Emoji is { } e
                    ? new LiveChatEmojiInfo(e.EmojiId, e.Shortcut, e.AccessibilityLabel, e.IsCustomEmoji,
                        PickThumb(e.Thumbnails))
                    : null))
        ];
    }

    private static LiveChatColorPalette MapColors(LiveChatColors c)
    {
        return new LiveChatColorPalette(
            c.HeaderBackground, c.HeaderText, c.BodyBackground, c.BodyText, c.AuthorNameText, c.TimestampText);
    }

    private static string? PickThumb(IReadOnlyList<Thumbnail> thumbs)
    {
        return thumbs.Count == 0
            ? null
            : thumbs.OrderByDescending(static t => t.Width * t.Height).First().Url.ToString();
    }

    private sealed class WrappedLiveChatSession(LiveChatSession inner) : ILiveChatSession
    {
        public string VideoId => inner.VideoId.Value;

        public LiveChatFeedMode Mode => inner.Mode == LiveChatMode.LiveChat
            ? LiveChatFeedMode.LiveChat
            : LiveChatFeedMode.TopChat;

        public bool IsReplay => inner.IsReplay;
        public bool CanSendMessages => inner.CanSendMessages;

        public async IAsyncEnumerable<LiveChatItem> ReadEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var evt in inner.ReadEventsAsync(cancellationToken).ConfigureAwait(false))
                yield return MapEvent(evt);
        }

        public async Task<LiveChatMessageItem?> SendMessageAsync(
            string message,
            CancellationToken cancellationToken = default)
        {
            var sent = await inner.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
            return sent is null ? null : MapTextMessage(sent);
        }

        public void Dispose()
        {
            inner.Dispose();
        }
    }

    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        [
            typeof(ChannelIdStringConverter),
            typeof(VideoIdStringConverter)
        ])]
    [JsonSerializable(typeof(LiveChatEvent))]
    [JsonSerializable(typeof(LiveChatTextMessage))]
    [JsonSerializable(typeof(LiveChatSuperChat))]
    [JsonSerializable(typeof(LiveChatSuperSticker))]
    [JsonSerializable(typeof(LiveChatMembership))]
    [JsonSerializable(typeof(LiveChatGiftMembership))]
    [JsonSerializable(typeof(LiveChatPinnedMessage))]
    [JsonSerializable(typeof(LiveChatBannerRemoved))]
    [JsonSerializable(typeof(LiveChatMessageDeleted))]
    [JsonSerializable(typeof(LiveChatAuthorMessagesDeleted))]
    [JsonSerializable(typeof(LiveChatModeChanged))]
    [JsonSerializable(typeof(LiveChatPollUpdate))]
    [JsonSerializable(typeof(LiveChatPollClosed))]
    [JsonSerializable(typeof(LiveChatSystemNotice))]
    [JsonSerializable(typeof(LiveChatAuthor))]
    [JsonSerializable(typeof(LiveChatBadge))]
    [JsonSerializable(typeof(LiveChatEmoji))]
    [JsonSerializable(typeof(LiveChatMessageRun))]
    [JsonSerializable(typeof(LiveChatColors))]
    [JsonSerializable(typeof(LiveChatPollChoice))]
    [JsonSerializable(typeof(Thumbnail))]
    private sealed partial class ArchivedLiveChatJsonContext : JsonSerializerContext;

    private sealed class ChannelIdStringConverter : JsonConverter<ChannelId>
    {
        public override ChannelId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return ChannelId.Parse(reader.GetString() ?? string.Empty);
        }

        public override void Write(Utf8JsonWriter writer, ChannelId value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.Value);
        }
    }

    private sealed class VideoIdStringConverter : JsonConverter<VideoId>
    {
        public override VideoId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return VideoId.Parse(reader.GetString() ?? string.Empty);
        }

        public override void Write(Utf8JsonWriter writer, VideoId value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.Value);
        }
    }
}