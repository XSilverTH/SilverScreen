namespace SilverScreen.Core.Browsing.Channel;

public sealed record ChannelTabPage<T>(IReadOnlyList<T> Items, string? ContinuationToken = null);
