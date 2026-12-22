using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Account.Profile;

[View(Composable = true)]
public sealed partial class AccountSignedInCardView(
    AccountViewModel viewModel,
    IThumbnailService thumbnails)
    : View<Box, AccountViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<AccountSignedInCardView>();

    protected override void OnViewModelBound()
    {
        Bind(SignedInDisplayName, l => l.Label_)
            .From(vm => vm.DisplayName);

        Bind(SignedInAvatarPicture, a => a.CustomImage)
            .FromAsync(vm => vm.AvatarUrl, LoadAvatarAsync)
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                    MediaStackState.Apply(SignedInAvatarStack, state, SignedInAvatarPicture.CustomImage is not null);
            });

        Bind(WatchHistorySection, w => w.Visible)
            .From(vm => vm.IsWatchHistoryTrackingEnabled);

        Bind(PauseWatchHistorySwitch, s => s.Active)
            .From(vm => vm.IsWatchHistoryPaused)
            .TwoWay();

        BindingLifetime.OnRetire(() => SignedInAvatarPicture.CustomImage = null!);
    }

    private async Task<Paintable?> LoadAvatarAsync(string? avatarUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(avatarUrl))
            return null;

        try
        {
            var thumbnail = await thumbnails.GetThumbnailAsync(avatarUrl, ct).ConfigureAwait(false);
            if (thumbnail is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(thumbnail.LocalPath, 128, 128, ct)
                .ConfigureAwait(false);
            return pixbuf is null ? null : Texture.NewForPixbuf(pixbuf);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            Logger.Debug("Failed to load account avatar");
            return null;
        }
    }

    private void OnSignOutClicked()
    {
        ViewModel.ClearSessionAsync().FireAndForget(Logger);
    }
}