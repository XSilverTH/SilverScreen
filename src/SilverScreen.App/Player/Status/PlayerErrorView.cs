using Adw;
using Giral;
using SilverScreen.Core.Domain;

namespace SilverScreen.Player.Status;

/// <summary>
///     Encapsulates the player error page, error classification, retry trigger, and technical detail viewer.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerErrorView : View<StatusPage>
{
    public PlayerErrorInfo? CurrentErrorInfo { get; private set; }

    public event EventHandler? RetryRequested;
    public event EventHandler? BrowserRequested;

    protected override void OnInitialized()
    {
        SyncOverlayTarget(false);
        Lifetime.OnRetire(() =>
        {
            RetryRequested = null;
            BrowserRequested = null;
        });
    }

    public void ShowError(string detail, VideoSummary? failedVideo)
    {
        CurrentErrorInfo = PlayerErrorClassifier.Classify(detail);

        Root.IconName = CurrentErrorInfo.IconName;
        Root.Title = CurrentErrorInfo.Title;
        Root.Description = CurrentErrorInfo.Message;
        PlayerErrorDetailLabel.SetText(CurrentErrorInfo.TechnicalDetail);
        PlayerErrorDetailBox.SetVisible(false);
        PlayerErrorToggleDetailButton.SetLabel("Show technical details");

        var canOpenBrowser = failedVideo is not null && !string.IsNullOrWhiteSpace(failedVideo.Id);
        PlayerErrorBrowserButton.SetVisible(canOpenBrowser);

        SyncOverlayTarget(true);
    }

    public void ClearError()
    {
        SyncOverlayTarget(false);
        CurrentErrorInfo = null;
    }

    private void SyncOverlayTarget(bool visible)
    {
        Root.SetVisible(visible);
        if (Root.GetParent() is ViewHost host)
        {
            host.SetVisible(visible);
            host.CanTarget = visible;
        }
    }

    private void OnRetryClicked()
    {
        ClearError();
        RetryRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnBrowserClicked()
    {
        BrowserRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnToggleDetailClicked()
    {
        var isVisible = !PlayerErrorDetailBox.GetVisible();
        PlayerErrorDetailBox.SetVisible(isVisible);
        PlayerErrorToggleDetailButton.SetLabel(isVisible ? "Hide technical details" : "Show technical details");
    }
}