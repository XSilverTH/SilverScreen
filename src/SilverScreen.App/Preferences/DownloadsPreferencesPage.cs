using Adw;
using Giral;
using Giral.Adwaita;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Downloads;

namespace SilverScreen.Preferences;

[View]
public sealed partial class DownloadsPreferencesPage(PreferencesViewModel viewModel)
    : View<PreferencesPage, PreferencesViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<DownloadsPreferencesPage>();
    private readonly List<ActionRow> _presetRows = [];

    protected override void OnViewModelBound()
    {
        Bind(LibraryFolderRow, r => r.Subtitle)
            .From(vm => vm.LibraryDirectory);

        Bind(LibraryFolderResetButton, b => b.Sensitive)
            .From(vm => vm.CanResetLibraryDirectory);

        Bind(MaxConcurrentDownloadsRow, r => r.Value)
            .From(vm => vm.MaxConcurrentDownloads)
            .TwoWay()
            .Convert(static count => (double)count, static val => (int)Math.Round(val));

        Bind(ShowCustomDownloadRow, r => r.Active)
            .From(vm => vm.ShowCustomDownloadOption)
            .TwoWay();

        Observe(ViewModel, vm => vm.DownloadPresets, RebuildPresetRows);
    }

    private void RebuildPresetRows(EquatableArray<DownloadPreset> presets)
    {
        foreach (var row in _presetRows)
            DownloadPresetsGroup.Remove(row);
        _presetRows.Clear();

        if (presets.Length == 0)
        {
            var emptyRow = ActionRow.New();
            emptyRow.Title = "No presets saved";
            emptyRow.Subtitle = "Create one here or choose “Save as preset…” in the download dialog";
            emptyRow.Sensitive = false;
            DownloadPresetsGroup.Add(emptyRow);
            _presetRows.Add(emptyRow);
            return;
        }

        foreach (var preset in presets)
        {
            var captured = preset;
            var row = ActionRow.New();
            row.Title = captured.Name;
            row.Subtitle = captured.Options.FormatSummary();

            var editBtn = Button.NewFromIconName("document-edit-symbolic");
            editBtn.TooltipText = "Edit preset";
            editBtn.Valign = Align.Center;
            editBtn.AddCssClass("flat");
            editBtn.AddCssClass("circular");
            editBtn.OnClicked += (_, _) => OpenPresetEditorAsync(captured).FireAndForget(Logger);

            var deleteBtn = Button.NewFromIconName("user-trash-symbolic");
            deleteBtn.TooltipText = "Delete preset";
            deleteBtn.Valign = Align.Center;
            deleteBtn.AddCssClass("flat");
            deleteBtn.AddCssClass("circular");
            deleteBtn.OnClicked += (_, _) => ViewModel.DeleteDownloadPreset(captured.Id);

            row.AddSuffix(editBtn);
            row.AddSuffix(deleteBtn);
            DownloadPresetsGroup.Add(row);
            _presetRows.Add(row);
        }
    }

    private async Task OnBrowseLibraryFolderClicked(CancellationToken ct)
    {
        try
        {
            var currentDir = ViewModel.LibraryDirectory;
            var folder = await Files.SelectFolderAsync(new FolderPickerOptions
            {
                Title = "Choose Download Folder",
                AcceptLabel = "Select",
                InitialFolderPath = Directory.Exists(currentDir) ? currentDir : null
            }, ct);
            var path = folder?.GetPath();
            if (string.IsNullOrWhiteSpace(path) || IsRetired)
                return;

            ViewModel.LibraryDirectory = path;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to select download folder");
        }
    }

    private void OnResetLibraryFolderClicked()
    {
        ViewModel.ResetLibraryDirectory();
    }

    private Task OnAddPresetClicked(CancellationToken ct)
    {
        return OpenPresetEditorAsync(null, ct);
    }

    private async Task OpenPresetEditorAsync(DownloadPreset? existing, CancellationToken ct = default)
    {
        var result = await Root.ShowDialogAsync<DownloadOptionsDialog, DownloadOptionsRequest, DownloadOptionsResult>(
            Context,
            new DownloadOptionsRequest([], existing?.Options, true, existing),
            cancellationToken: ct);

        if (IsRetired || !result.HasResponse || result.Value?.SavedPreset is not { } saved)
            return;

        ViewModel.SaveDownloadPreset(saved);
    }
}
