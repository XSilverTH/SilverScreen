namespace SilverScreen.Core.Domain;

/// <summary>
///     Represents an individual channel credited on a video (single or multichannel/collaborative upload).
/// </summary>
public sealed record VideoChannel(
    string Name,
    string Url,
    string? Handle = null,
    string? AvatarUrl = null,
    long? SubscriberCount = null,
    bool IsVerified = false)
{
    public const string PlaceholderChannelId = "UC0000000000000000000000";

    public bool IsNavigable => IsNavigableUrl(Url);

    public static bool IsNavigableUrl(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) &&
               !url.Contains(PlaceholderChannelId, StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatDisplayName(IReadOnlyList<VideoChannel>? channels, string fallbackName)
    {
        if (channels is null || channels.Count == 0)
            return fallbackName;

        if (channels.Count == 1)
            return string.IsNullOrWhiteSpace(fallbackName) ? channels[0].Name : fallbackName;

        if (channels.Count == 2)
            return $"{channels[0].Name} and {channels[1].Name}";

        return $"{channels[0].Name} and {channels.Count - 1} more";
    }
}
