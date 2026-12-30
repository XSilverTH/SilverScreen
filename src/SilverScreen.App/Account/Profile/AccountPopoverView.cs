using Adw;
using Gdk;
using Giral;
using Serilog;
using SilverScreen.Account.Auth;
using SilverScreen.Common;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Account.Profile;

[View(Composable = true)]
public sealed partial class AccountPopoverView(
    AccountViewModel viewModel,
    IThumbnailService thumbnails,
    INativeAuthService authService,
    INotificationService notifications)
    : View<Bin, AccountViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<AccountPopoverView>();
    private bool _editing;
    private bool _isSaving;

    protected override void OnInitialized()
    {
        Lifetime.OnRetire(ClearBuffer);
    }

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.PresentationStatus, _ => RenderCurrentState());
        Observe(static vm => vm.IsOfflineMode, _ => RenderCurrentState());

        Bind(SignedInDisplayName, l => l.Label_).From(vm => vm.DisplayName);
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
        Bind(PauseWatchHistoryTile, t => t.Visible).From(vm => vm.IsWatchHistoryTrackingEnabled);
        Bind(PauseWatchHistoryTile, t => t.Active).From(vm => vm.IsWatchHistoryPaused).TwoWay();
        Bind(ManualHeading, l => l.Label_)
            .From(vm => vm.HasManualSession ? "Replace with manual session" : "Add manual session");

        BindingLifetime.OnRetire(() => SignedInAvatarPicture.CustomImage = null!);
    }

    private void RenderCurrentState()
    {
        if (ViewModel.IsOfflineMode)
        {
            _editing = false;
            AccountStack.VisibleChildName = "offline";
            return;
        }

        RenderPresentationStatus(ViewModel.PresentationStatus);
    }

    private void RenderPresentationStatus(AccountProfilePresentationStatus status)
    {
        if (_editing)
        {
            AccountStack.VisibleChildName = "manual";
            return;
        }

        if (status == AccountProfilePresentationStatus.Ready)
        {
            AccountStack.VisibleChildName = "signed_in";
            return;
        }

        AccountStack.VisibleChildName = "status";
        switch (status)
        {
            case AccountProfilePresentationStatus.Checking:
                StatusTitle.SetText("Checking your YouTube account");
                StatusDescription.SetText("Your saved session is being verified.");
                SetStatusVisibility(true, true, true, false, false, false, true);
                break;
            case AccountProfilePresentationStatus.Rejected:
                StatusTitle.SetText("Sign in again");
                StatusDescription.SetText(
                    "Your YouTube session has expired. Your saved credentials are kept until you choose to sign out.");
                GoogleButton.SetCssClass("suggested-action", true);
                SetStatusVisibility(true, false, true, false, true, true, true);
                break;
            case AccountProfilePresentationStatus.Unavailable:
                StatusTitle.SetText("Couldn’t verify your account");
                StatusDescription.SetText(
                    "YouTube couldn’t verify your account. Your saved session is kept. Try again.");
                GoogleButton.SetCssClass("suggested-action", false);
                SetStatusVisibility(true, false, true, true, true, true, true);
                break;
            default:
                GoogleButton.SetCssClass("suggested-action", true);
                SetStatusVisibility(false, false, false, false, true, true, false);
                break;
        }
    }

    private void SetStatusVisibility(bool title, bool spinner, bool desc, bool retry, bool google, bool manual,
        bool signOut)
    {
        StatusHeaderBox.Visible = title || spinner;
        StatusSpinner.Visible = spinner;
        StatusTitle.Visible = title;
        StatusDescription.Visible = desc;
        RetryButton.Visible = retry;
        GoogleButton.Visible = google;
        ManualButton.Visible = manual;
        SignOutButton.Visible = signOut;
    }

    private async Task<Paintable?> LoadAvatarAsync(string? avatarUrl, CancellationToken ct)
    {
        return await ImagePixbufLoader.LoadTextureAsync(thumbnails, avatarUrl, 128, 128, ct).ConfigureAwait(false);
    }

    private void OnGoogleSignInClicked()
    {
        Root.PopdownAncestorPopover();
        StartNativeAuthAsync().FireAndForget(Logger);
    }

    private async Task StartNativeAuthAsync()
    {
        try
        {
            await authService.StartAuthAsync().ConfigureAwait(false);
        }
        catch (SessionPersistenceException)
        {
            notifications.ShowToast("Could not save the YouTube session because the system keyring is unavailable.");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to run native auth");
            notifications.ShowToast("An error occurred during sign-in.");
        }
    }

    private void OnManualCookiesClicked()
    {
        _editing = true;
        ResetManualEditor();
        AccountStack.VisibleChildName = "manual";
    }

    private void OnRetryClicked()
    {
        ViewModel.RefreshProfile();
    }

    private void OnSignOutClicked()
    {
        ViewModel.ClearSessionAsync().FireAndForget(Logger);
    }

    private void OnEnterOfflineClicked()
    {
        Root.PopdownAncestorPopover();
        ViewModel.SetOfflineMode(true);
    }

    private void OnGoOnlineClicked()
    {
        Root.PopdownAncestorPopover();
        ViewModel.SetOfflineMode(false);
    }

    private void OnManualCancelClicked()
    {
        if (_isSaving) return;
        _editing = false;
        ResetManualEditor();
        RenderPresentationStatus(ViewModel.PresentationStatus);
    }

    private async Task OnManualSaveClicked(CancellationToken cancellationToken)
    {
        if (_isSaving) return;

        SetSaving(true);
        ManualErrorLabel.SetVisible(false);
        try
        {
            var buffer = ManualEditor.Buffer ?? throw new InvalidOperationException("Text buffer not initialized.");
            buffer.GetBounds(out var start, out var end);
            if (!await ViewModel.SaveManualSessionAsync(buffer.GetText(start, end, true)))
            {
                if (cancellationToken.IsCancellationRequested || IsRetired) return;
                SetSaving(false);
                ManualErrorLabel.SetText(ViewModel.ManualSessionError ?? "Could not save the session. Try again.");
                ManualErrorLabel.SetVisible(true);
                return;
            }

            _editing = false;
            ResetManualEditor();
            RenderCurrentState();
        }
        catch (Exception e)
        {
            Logger.Error(e, "Failed to save manual session");
            if (!cancellationToken.IsCancellationRequested && !IsRetired)
                SetSaving(false);
        }
    }

    private void OnUnmap()
    {
        if (!_editing) return;
        _editing = false;
        ResetManualEditor();
        RenderCurrentState();
    }

    private void ResetManualEditor()
    {
        SetSaving(false);
        ClearBuffer();
        ManualErrorLabel.SetVisible(false);
    }

    private void SetSaving(bool saving)
    {
        _isSaving = saving;
        ManualEditor.Sensitive = !saving;
        ManualCancelButton.Sensitive = !saving;
        ManualSaveButton.Sensitive = !saving;
        ManualSaveStack.VisibleChildName = saving ? "loading" : "idle";
    }

    private void ClearBuffer()
    {
        if (IsInitialized)
            ManualEditor.Buffer?.SetText(string.Empty, 0);
    }
}