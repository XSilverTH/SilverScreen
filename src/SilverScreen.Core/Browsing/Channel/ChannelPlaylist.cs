using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Browsing.Channel;

public sealed record ChannelPlaylist(string Id, string Title, int? ItemCount, string? ThumbnailUrl);

public sealed record ChannelPlaylistItem(string Title, VideoSummary? Video, string? UnavailableReason);
