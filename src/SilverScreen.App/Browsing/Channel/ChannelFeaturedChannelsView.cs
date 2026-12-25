using Adw;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Shell.Navigation;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelFeaturedChannelsView(
    IChannelFeaturedChannelsService service,
    IThumbnailService thumbnails,
    INavigationService navigation) : View<Bin>, IChannelSectionView
{
    private const int AvatarSize = 36;
    private static readonly ILogger Logger = Log.ForContext<ChannelFeaturedChannelsView>();
    private ChannelSectionList<FeaturedChannel> _list = null!;

    public ScrolledWindow ScrolledWindow => _list.ScrolledWindow;
    public bool IsLoading => _list.IsLoading;
    public event EventHandler<bool>? RefreshLoadingChanged
    {
        add => _list.RefreshLoadingChanged += value;
        remove => _list.RefreshLoadingChanged -= value;
    }

    protected override void OnInitialized()
    {
        _list = new ChannelSectionList<FeaturedChannel>(ViewAsync,
            new("No featured channels", "This creator has not featured any channels.",
                "Could not load featured channels", "system-users-symbolic"),
            service.GetPageAsync, CreateRow, static channel => channel.Url);
        Root.Child = _list.Widget;
        Lifetime.OnRetire(_list.Dispose);
    }

    public void SetChannel(string channel, string name) => _list.SetChannel(channel, name);
    public Task RefreshAsync() => _list.RefreshAsync();
    public object? CaptureState() => _list.CaptureState();
    public void RestoreState(object? state) => _list.RestoreState(state);

    private ListBoxRow CreateRow(FeaturedChannel channel, CancellationToken rowLifetime)
    {
        var row = ActionRow.New();
        row.UseMarkup = false;
        row.Title = channel.Name;
        row.TitleLines = 1;
        row.Subtitle = FormatSubtitle(channel);
        row.SubtitleLines = 1;

        var avatar = Avatar.New(AvatarSize, null, false);
        avatar.Valign = Align.Center;
        row.AddPrefix(avatar);
        if (!string.IsNullOrEmpty(channel.AvatarUrl))
            LoadAvatarAsync(avatar, channel.AvatarUrl, rowLifetime).FireAndForget(Logger);

        ChannelRowAction.Add(row, "go-next-symbolic", $"Open channel: {channel.Name}",
            () => navigation.NavigateToChannel(channel.Url, channel.Name));
        return row;
    }

    private static string FormatSubtitle(FeaturedChannel channel)
    {
        if (channel.SubscriberCount is not { } count)
            return channel.Handle ?? string.Empty;

        var subscribers = ChannelFormatter.FormatSubscribers(count);
        return channel.Handle is { } handle ? $"{handle} · {subscribers}" : subscribers;
    }

    private async Task LoadAvatarAsync(Avatar avatar, string url, CancellationToken rowLifetime)
    {
        try
        {
            using var texture = await ImagePixbufLoader
                .LoadTextureAsync(thumbnails, url, AvatarSize * 2, AvatarSize * 2, rowLifetime).ConfigureAwait(false);
            if (texture is not null)
                await ViewAsync.InvokeAsync(() => avatar.CustomImage = texture, rowLifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (rowLifetime.IsCancellationRequested || !ViewAsync.Lifetime.IsActive)
        {
        }
    }
}
