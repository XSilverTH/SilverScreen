using Giral;
using Gtk;
using Serilog;

namespace SilverScreen.Account.Profile;

[View(Composable = true)]
public sealed partial class AccountManualSessionEditorView(AccountViewModel viewModel)
    : View<Box, AccountViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<AccountManualSessionEditorView>();
    private bool _isSaving;

    public event EventHandler? EditingCompleted;

    protected override void OnInitialized()
    {
        Lifetime.OnRetire(ClearBuffer);
    }

    protected override void OnViewModelBound()
    {
        Bind(ManualHeading, l => l.Label_)
            .From(vm => vm.HasManualSession ? "Replace with manual session" : "Add manual session");
    }

    public void Reset()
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

    private void OnCancelClicked()
    {
        if (_isSaving)
            return;
        Reset();
        EditingCompleted?.Invoke(this, EventArgs.Empty);
    }

    private async Task OnSaveClicked(CancellationToken cancellationToken)
    {
        if (_isSaving)
            return;

        SetSaving(true);
        ManualErrorLabel.SetVisible(false);
        try
        {
            var text = GetText();
            if (!await ViewModel.SaveManualSessionAsync(text))
            {
                if (cancellationToken.IsCancellationRequested || IsRetired)
                    return;
                SetSaving(false);
                ManualErrorLabel.SetText(ViewModel.ManualSessionError ?? "Could not save the session. Try again.");
                ManualErrorLabel.SetVisible(true);
                return;
            }

            Reset();
            EditingCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception e)
        {
            Logger.Error(e, "Failed to save manual session");
            if (!cancellationToken.IsCancellationRequested && !IsRetired)
                SetSaving(false);
        }
    }

    private string GetText()
    {
        var buffer = ManualEditor.Buffer ?? throw new InvalidOperationException("Text buffer not initialized.");
        buffer.GetBounds(out var start, out var end);
        return buffer.GetText(start, end, true);
    }

    private void ClearBuffer()
    {
        if (IsInitialized)
            ManualEditor.Buffer?.SetText(string.Empty, 0);
    }
}