using Adw;
using Giral;

namespace SilverScreen.Player.Status;

/// <summary>
///     Player error status page reactively bound to <see cref="PlayerViewModel.Error" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerErrorView(PlayerViewModel viewModel) : View<StatusPage>
{
    protected override void OnInitialized()
    {
        SyncOverlayTarget(false);
        ViewBindings.For(viewModel).Observe(static vm => vm.Error, ApplyError);
    }

    private void ApplyError(PlayerErrorState? error)
    {
        if (error is null)
        {
            SyncOverlayTarget(false);
            return;
        }

        Root.IconName = error.Info.IconName;
        Root.Title = error.Info.Title;
        Root.Description = error.Info.Message;
        PlayerErrorDetailLabel.SetText(error.Info.TechnicalDetail);
        PlayerErrorDetailBox.SetVisible(false);
        PlayerErrorToggleDetailButton.SetLabel("Show technical details");

        var canOpenBrowser = error.FailedVideo is not null && !string.IsNullOrWhiteSpace(error.FailedVideo.Id);
        PlayerErrorBrowserButton.SetVisible(canOpenBrowser);

        SyncOverlayTarget(true);
    }

    private void SyncOverlayTarget(bool visible)
    {
        Root.SetVisible(visible);
        if (Root.GetParent() is not ViewHost host) return;
        host.SetVisible(visible);
        host.CanTarget = visible;
    }

    private void OnRetryClicked()
    {
        viewModel.Retry();
    }

    private void OnBrowserClicked()
    {
        viewModel.OpenFailedVideoInBrowser();
    }

    private void OnToggleDetailClicked()
    {
        var isVisible = !PlayerErrorDetailBox.GetVisible();
        PlayerErrorDetailBox.SetVisible(isVisible);
        PlayerErrorToggleDetailButton.SetLabel(isVisible ? "Hide technical details" : "Show technical details");
    }
}
