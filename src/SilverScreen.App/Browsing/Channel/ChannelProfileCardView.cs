using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelProfileCardView(
    ChannelViewModel viewModel,
    IThumbnailService thumbnails)
    : View<Box, ChannelViewModel>(viewModel)
{
    private const int AvatarSize = 80;
    private static readonly ILogger Logger = Log.ForContext<ChannelProfileCardView>();

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.State, Render);

        Bind(ChannelAvatarPicture, p => p.Paintable)
            .FromAsync(static vm => vm.State.AvatarUrl, LoadAvatarAsync)
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(_ =>
            {
                if (!IsRetired)
                    ChannelAvatarStack.VisibleChildName = ChannelAvatarPicture.Paintable is not null
                        ? "picture"
                        : "placeholder";
            });
    }

    private void Render(ChannelViewState state)
    {
        ChannelName.SetText(state.Name);

        var handle = ChannelFormatter.ExtractHandle(state.Url);
        var hasHandle = !string.IsNullOrWhiteSpace(handle);
        ChannelHandle.Visible = hasHandle;
        if (hasHandle)
            ChannelHandle.SetText(handle!);

        ChannelSubscribers.Visible = state.SubscriberCount is not null;
        if (state.SubscriberCount is { } subs)
            ChannelSubscribers.SetText(ChannelFormatter.FormatSubscribers(subs));

        ChannelMetaDot1.Visible = ChannelHandle.Visible && ChannelSubscribers.Visible;

        var hasDescription = !string.IsNullOrWhiteSpace(state.Description);
        ChannelDescriptionScroller.Visible = hasDescription;
        ChannelDescription.Buffer?.SetText(state.Description ?? string.Empty, -1);
    }

    private async Task<Paintable?> LoadAvatarAsync(string? avatarUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(avatarUrl))
            return null;

        try
        {
            var result = await thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (result is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(result.LocalPath, AvatarSize, AvatarSize, ct)
                .ConfigureAwait(false);
            if (pixbuf is null)
                return null;

            return Texture.NewForPixbuf(pixbuf);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load channel avatar");
            return null;
        }
    }
}
