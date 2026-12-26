using Adw;
using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Shell.Navigation;
using Constants = Gdk.Constants;

namespace SilverScreen.Browsing.Channel;

[View]
public sealed partial class ChannelFeaturedCardView(
    IThumbnailService thumbnails,
    INavigationService navigation) : View<Bin, FeaturedChannel>
{
    private const int AvatarPixelSize = 112;
    private static readonly ILogger Logger = Log.ForContext<ChannelFeaturedCardView>();
    private readonly NativeMemoryPressure _texturePressure = new();

    protected override void OnInitialized()
    {
        Lifetime.OnRetire(_texturePressure.Dispose);

        var click = GestureClick.New();
        click.Button = 1;
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onReleased = OnCardReleased;
        click.OnReleased += onReleased;
        Card.AddController(click);

        var keyController = EventControllerKey.New();
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey = OnKeyPressed;
        keyController.OnKeyPressed += onKey;
        Card.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            click.OnReleased -= onReleased;
            Card.RemoveController(click);
            keyController.OnKeyPressed -= onKey;
            Card.RemoveController(keyController);
        });
    }

    protected override void OnViewModelBound()
    {
        var channel = ViewModel;
        NameLabel.SetText(channel.Name);
        AvatarFallback.Text = channel.Name;
        AvatarPicture.AlternativeText = $"{channel.Name} avatar";

        var hasHandle = !string.IsNullOrWhiteSpace(channel.Handle);
        HandleLabel.SetText(hasHandle ? channel.Handle! : string.Empty);
        HandleLabel.Visible = hasHandle;

        if (channel.SubscriberCount is { } count)
        {
            var subscribers = ChannelFormatter.FormatSubscribers(count);
            SubscribersLabel.SetText(subscribers);
            SubscribersLabel.Visible = true;
            Card.TooltipText = hasHandle
                ? $"{channel.Name} ({channel.Handle}) · {subscribers}"
                : $"{channel.Name} · {subscribers}";
        }
        else
        {
            SubscribersLabel.SetText(string.Empty);
            SubscribersLabel.Visible = false;
            Card.TooltipText = hasHandle ? $"{channel.Name} ({channel.Handle})" : channel.Name;
        }

        var hasAvatar = !string.IsNullOrWhiteSpace(channel.AvatarUrl);
        MediaStackState.Reset(AvatarStack, hasAvatar);

        if (hasAvatar)
        {
            var url = channel.AvatarUrl!;
            Bind(AvatarPicture, p => p.Paintable)
                .FromAsync(ct => LoadAvatarAsync(url, ct))
                .LatestWins()
                .Owned()
                .PendingValue(null)
                .OnStateChanged(state =>
                {
                    if (IsRetired)
                        return;

                    _texturePressure.Track(ImagePixbufLoader.EstimateTextureBytes(AvatarPicture.Paintable));
                    MediaStackState.Apply(AvatarStack, state, AvatarPicture.Paintable is not null);
                });
        }

        BindingLifetime.OnRetire(() =>
        {
            AvatarPicture.SetPaintable(null);
            _texturePressure.Release();
            AvatarStack.VisibleChildName = MediaStackState.Loading;
            NameLabel.SetText(string.Empty);
            HandleLabel.SetText(string.Empty);
            HandleLabel.Visible = false;
            SubscribersLabel.SetText(string.Empty);
            SubscribersLabel.Visible = false;
            Card.TooltipText = string.Empty;
        });
    }

    private async Task<Paintable?> LoadAvatarAsync(string url, CancellationToken ct)
    {
        try
        {
            return await ImagePixbufLoader
                .LoadTextureAsync(thumbnails, url, AvatarPixelSize, AvatarPixelSize, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load avatar for featured channel");
            return null;
        }
    }

    private void OnCardReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (TryGetViewModel(out var channel))
            navigation.NavigateToChannel(channel.Url, channel.Name);
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired || !TryGetViewModel(out var channel))
            return false;

        if (args.Keyval is Constants.KEY_Return or Constants.KEY_KP_Enter or Constants.KEY_space)
        {
            navigation.NavigateToChannel(channel.Url, channel.Name);
            return true;
        }

        return false;
    }
}
