using Giral;
using Gtk;
using Serilog;
using SilverScreen.Account.Auth;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;

namespace SilverScreen.Account.Profile;

[View(Composable = true)]
public sealed partial class AccountStatusPageView(
    AccountViewModel viewModel,
    INativeAuthService authService,
    INotificationService notifications)
    : View<Box, AccountViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<AccountStatusPageView>();

    public event EventHandler? OpenManualEditorRequested;

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.PresentationStatus, RenderStatus);
    }

    private void RenderStatus(AccountProfilePresentationStatus status)
    {
        switch (status)
        {
            case AccountProfilePresentationStatus.Checking:
                StatusTitle.SetText("Checking your YouTube account");
                StatusDescription.SetText("Your saved session is being verified.");
                SetVisibility(true, true, true, false, false, false, true);
                break;
            case AccountProfilePresentationStatus.Rejected:
                StatusTitle.SetText("Sign in again");
                StatusDescription.SetText(
                    "Your YouTube session has expired. Your saved credentials are kept until you choose to sign out.");
                GoogleButton.AddCssClass("suggested-action");
                SetVisibility(true, false, true, false, true, true, true);
                break;
            case AccountProfilePresentationStatus.Unavailable:
                StatusTitle.SetText("Couldn’t verify your account");
                StatusDescription.SetText(
                    "YouTube couldn’t verify your account. Your saved session is kept. Try again.");
                GoogleButton.RemoveCssClass("suggested-action");
                SetVisibility(true, false, true, true, true, true, true);
                break;
            case AccountProfilePresentationStatus.SignedOut:
            default:
                GoogleButton.AddCssClass("suggested-action");
                SetVisibility(false, false, false, false, true, true, false);
                break;
        }
    }

    private void SetVisibility(bool title, bool spinner, bool desc, bool retry, bool google, bool manual, bool signOut)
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

    private void OnGoogleSignInClicked()
    {
        CloseHostPopover();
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
        OpenManualEditorRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnRetryClicked()
    {
        ViewModel.RefreshProfile();
    }

    private void OnSignOutClicked()
    {
        ViewModel.ClearSessionAsync().FireAndForget(Logger);
    }

    private void CloseHostPopover()
    {
        for (var parent = Root.GetParent(); parent is not null; parent = parent.GetParent())
            if (parent is Popover popover)
            {
                popover.Popdown();
                return;
            }
    }
}