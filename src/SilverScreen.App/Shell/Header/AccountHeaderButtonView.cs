using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Account.Profile;
using SilverScreen.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Account header button with declarative reactive status/avatar bindings and a lazily mounted
///     <see cref="AccountPopoverView" />.
/// </summary>
[View(Composable = true)]
public sealed partial class AccountHeaderButtonView(
    AccountViewModel viewModel,
    IThumbnailService thumbnails)
    : View<MenuButton, AccountViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<AccountHeaderButtonView>();

    protected override void OnViewModelBound()
    {
        Bind(AccountStatusStack, s => s.VisibleChildName)
            .From(vm => vm.HasManualSession, vm => vm.ProfileStatus, static (hasManual, status) =>
            {
                var effective = hasManual ? status : AccountProfilePresentationStatus.SignedOut;
                return effective switch
                {
                    AccountProfilePresentationStatus.Ready => "avatar",
                    AccountProfilePresentationStatus.Checking => "checking",
                    AccountProfilePresentationStatus.Rejected
                        or AccountProfilePresentationStatus.Unavailable => "warning",
                    _ => "signed_out"
                };
            });

        Bind(Root, b => b.TooltipText)
            .From(vm => vm.HasManualSession, vm => vm.ProfileStatus, vm => vm.DisplayName,
                static (hasManual, status, displayName) =>
                {
                    var effective = hasManual ? status : AccountProfilePresentationStatus.SignedOut;
                    return effective switch
                    {
                        AccountProfilePresentationStatus.Ready => $"YouTube account: {displayName}",
                        AccountProfilePresentationStatus.Checking => "Checking YouTube account",
                        AccountProfilePresentationStatus.Rejected => "YouTube session expired — sign in again",
                        AccountProfilePresentationStatus.Unavailable => "Couldn’t verify YouTube account — retry",
                        _ => hasManual ? "YouTube account" : "Sign in to YouTube"
                    };
                });

        Bind(AccountAvatar, a => a.Text)
            .From(vm => vm.HasManualSession, vm => vm.ProfileStatus, vm => vm.DisplayName,
                static (hasManual, status, displayName) =>
                    hasManual && status == AccountProfilePresentationStatus.Ready ? displayName : string.Empty);

        Bind(AccountAvatar, a => a.ShowInitials)
            .From(vm => vm.HasManualSession, vm => vm.ProfileStatus,
                static (hasManual, status) => hasManual && status == AccountProfilePresentationStatus.Ready);

        Bind(AccountAvatar, a => a.CustomImage)
            .FromAsync(
                vm => vm.HasManualSession && vm.ProfileStatus == AccountProfilePresentationStatus.Ready
                    ? vm.AvatarUrl
                    : null,
                LoadAvatarAsync)
            .LatestWins()
            .Owned()
            .PendingValue(null);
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

            using var pixbuf =
                await ImagePixbufLoader.DecodeAsync(thumbnail.LocalPath, 48, 48, ct).ConfigureAwait(false);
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
            Logger.Warning(ex, "Failed avatar load");
            return null;
        }
    }

    private void OnPopoverVisibleChanged()
    {
        if (AccountPopover.GetVisible() && !AccountPopoverHost.IsLoaded)
            ViewAsync.Run(async ct => await AccountPopoverHost.LoadAsync(ct));
    }
}