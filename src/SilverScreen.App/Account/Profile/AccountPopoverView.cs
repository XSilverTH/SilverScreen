using Adw;
using Giral;

namespace SilverScreen.Account.Profile;

[View(Composable = true)]
public sealed partial class AccountPopoverView(AccountViewModel viewModel)
    : View<Bin, AccountViewModel>(viewModel)
{
    private bool _editing;
    private bool _statusWired;
    private bool _manualWired;

    protected override void OnViewModelBound()
    {
        Observe(static vm => vm.PresentationStatus, _ => UpdateStack());
    }

    private void UpdateStack()
    {
        if (_editing)
        {
            ViewAsync.Run(async ct =>
            {
                if (await ManualHost.LoadAsync(ct) is AccountManualSessionEditorView editor)
                {
                    WireManualEditor(editor);
                    AccountStack.VisibleChildName = "manual";
                }
            });
            return;
        }

        var isReady = ViewModel.PresentationStatus == AccountProfilePresentationStatus.Ready;
        if (isReady)
        {
            ViewAsync.Run(async ct =>
            {
                await SignedInHost.LoadAsync(ct);
                AccountStack.VisibleChildName = "signed_in";
            });
        }
        else
        {
            ViewAsync.Run(async ct =>
            {
                if (await StatusHost.LoadAsync(ct) is AccountStatusPageView status)
                {
                    WireStatusPage(status);
                    AccountStack.VisibleChildName = "status";
                }
            });
        }
    }

    private void WireStatusPage(AccountStatusPageView status)
    {
        if (_statusWired)
            return;
        _statusWired = true;
        status.OpenManualEditorRequested += OnOpenManualEditorRequested;
        Lifetime.OnRetire(() => status.OpenManualEditorRequested -= OnOpenManualEditorRequested);
    }

    private void WireManualEditor(AccountManualSessionEditorView editor)
    {
        if (_manualWired)
            return;
        _manualWired = true;
        editor.EditingCompleted += OnEditingCompleted;
        Lifetime.OnRetire(() => editor.EditingCompleted -= OnEditingCompleted);
    }

    private void OnOpenManualEditorRequested(object? sender, EventArgs e)
    {
        _editing = true;
        ViewAsync.Run(async ct =>
        {
            if (await ManualHost.LoadAsync(ct) is AccountManualSessionEditorView editor)
            {
                WireManualEditor(editor);
                editor.Reset();
                AccountStack.VisibleChildName = "manual";
            }
        });
    }

    private void OnEditingCompleted(object? sender, EventArgs e)
    {
        _editing = false;
        UpdateStack();
    }

    private void OnUnmap()
    {
        if (!_editing)
            return;
        _editing = false;
        if (ManualHost.MountedView is AccountManualSessionEditorView editor)
            editor.Reset();
        UpdateStack();
    }
}
