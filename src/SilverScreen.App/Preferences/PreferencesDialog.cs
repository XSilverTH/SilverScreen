using Adw;
using Gdk;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Downloads;
using Constants = Gdk.Constants;
using Functions = Gdk.Functions;
using ShortcutLabel = Adw.ShortcutLabel;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Preferences;

[View]
public sealed partial class PreferencesDialog(
    IPreferencesService preferencesService,
    INotificationService? notifications = null)
    : View<Adw.PreferencesDialog>
{
    private static readonly ILogger Logger = Log.ForContext<PreferencesDialog>();
    private readonly List<ActionRow> _presetRows = [];
    private readonly List<PreferencesGroup> _shortcutGroups = [];
    private readonly Dictionary<string, ShortcutRowHandle> _shortcutRowHandles = new(StringComparer.Ordinal);

    private readonly PreferencesViewModel _viewModel = new(preferencesService);

    private string? _capturingCommandId;
    private bool _initialized;
    private string? _lastValidatedMpvPath;
    private string? _lastValidatedYtDlpPath;
    private string _libraryDirectory = AppPreferences.GetDefaultLibraryDirectory();
    private bool _loading;

    private ScopedOperation<(string YtDlp, string Mpv), (ExecutablePathStatus YtDlp, ExecutablePathStatus Mpv)>?
        _pathValidation;

    private IReadOnlyDictionary<string, SwitchRow> _sponsorBlockCategoryRows = null!;

    protected override void OnInitialized()
    {
        _sponsorBlockCategoryRows = new Dictionary<string, SwitchRow>
        {
            [SponsorBlockCategories.Sponsor] = SponsorblockSponsorRow,
            [SponsorBlockCategories.SelfPromotion] = SponsorblockSelfpromoRow,
            [SponsorBlockCategories.InteractionReminder] = SponsorblockInteractionRow,
            [SponsorBlockCategories.Intro] = SponsorblockIntroRow,
            [SponsorBlockCategories.Outro] = SponsorblockOutroRow,
            [SponsorBlockCategories.Preview] = SponsorblockPreviewRow,
            [SponsorBlockCategories.Hook] = SponsorblockHookRow,
            [SponsorBlockCategories.Filler] = SponsorblockFillerRow
        };

        _pathValidation = ViewAsync.LatestWins<
            (string YtDlp, string Mpv),
            (ExecutablePathStatus YtDlp, ExecutablePathStatus Mpv)>(
            static (paths, ct) => Task.Run(() => (
                PreferencesViewModel.ValidateExecutablePath(paths.YtDlp),
                PreferencesViewModel.ValidateExecutablePath(paths.Mpv)), ct),
            result =>
            {
                if (IsRetired)
                    return;
                SetPathStatus(YtdlpStatusRow, YtdlpStatusLabel, result.YtDlp);
                SetPathStatus(MpvStatusRow, MpvStatusLabel, result.Mpv);
            },
            debounce: TimeSpan.FromMilliseconds(150));

        var keyController = EventControllerKey.New();
        keyController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKeyPressed =
            OnKeyPressed;
        keyController.OnKeyPressed += onKeyPressed;
        Root.AddController(keyController);

        Lifetime.OnRetire(() =>
        {
            keyController.OnKeyPressed -= onKeyPressed;
            Root.RemoveController(keyController);
        });

        BuildKeybindGroups();

        _loading = true;
        try
        {
            QualityModel.Splice(0, QualityModel.GetNItems(), VideoQualityChoices.Labels);
            ApplyEditorState(_viewModel.EditorState);
        }
        finally
        {
            _loading = false;
            _initialized = true;
        }
    }

    private void BuildKeybindGroups()
    {
        if (Commands is not { } registry)
            return;

        RebuildShortcutRows(registry);

        void OnRegistryChanged(object? sender, EventArgs args)
        {
            ViewAsync.Post(() =>
            {
                if (!IsRetired)
                    UpdateResetAllSensitivity(registry);
            });
        }

        registry.ShortcutChanged += OnRegistryChanged;
        Lifetime.OnRetire(() => registry.ShortcutChanged -= OnRegistryChanged);
        UpdateResetAllSensitivity(registry);
    }

    private void RebuildShortcutRows(CommandRegistry registry)
    {
        foreach (var group in _shortcutGroups)
            KeybindsPage.Remove(group);
        _shortcutGroups.Clear();
        _shortcutRowHandles.Clear();

        var grouped = registry.Commands
            .Where(static c => c.Remappable && !string.IsNullOrWhiteSpace(c.Title))
            .GroupBy(static c => string.IsNullOrWhiteSpace(c.Category) ? "General" : c.Category!)
            .OrderBy(static g => g.Min(static c => c.CategoryOrder))
            .ThenBy(static g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var category in grouped)
        {
            var group = PreferencesGroup.New();
            group.Title = category.Key;

            foreach (var cmd in category.OrderBy(static c => c.Order)
                         .ThenBy(static c => c.Title, StringComparer.OrdinalIgnoreCase))
            {
                var row = ActionRow.New();
                row.Title = cmd.Title!;
                if (!string.IsNullOrWhiteSpace(cmd.Description))
                    row.Subtitle = cmd.Description;

                var suffixBox = Box.New(Orientation.Horizontal, 6);
                suffixBox.Valign = Align.Center;

                var shortcutLabel = ShortcutLabel.New(cmd.DisplayAccelerators);
                var statusLabel = Label.New("Unassigned");
                statusLabel.AddCssClass("dim-label");

                var captureButton = Button.New();
                captureButton.Valign = Align.Center;
                captureButton.TooltipText = "Click and press a key combination to remap";
                captureButton.AddCssClass("flat");

                var clearButton = Button.NewFromIconName("edit-clear-symbolic");
                clearButton.Valign = Align.Center;
                clearButton.TooltipText = "Clear shortcut";
                clearButton.AddCssClass("flat");
                clearButton.AddCssClass("circular");

                var resetButton = Button.NewFromIconName("edit-undo-symbolic");
                resetButton.Valign = Align.Center;
                resetButton.TooltipText = "Reset to default";
                resetButton.AddCssClass("flat");
                resetButton.AddCssClass("circular");

                var handle = new ShortcutRowHandle(cmd, captureButton, shortcutLabel, statusLabel, clearButton,
                    resetButton);
                _shortcutRowHandles[cmd.Id] = handle;

                captureButton.OnClicked += (_, _) => ToggleCapture(cmd.Id);
                clearButton.OnClicked += (_, _) =>
                {
                    CancelCapture();
                    registry.ClearShortcut(cmd.Id);
                    UpdateShortcutHandle(handle);
                    UpdateResetAllSensitivity(registry);
                };
                resetButton.OnClicked += (_, _) =>
                {
                    CancelCapture();
                    registry.ResetShortcut(cmd.Id);
                    UpdateShortcutHandle(handle);
                    UpdateResetAllSensitivity(registry);
                };

                var cmdBindings = ViewBindings.For(cmd);
                cmdBindings.Observe(static c => c.DisplayAccelerators, _ => UpdateShortcutHandle(handle));
                cmdBindings.Observe(static c => c.HasOverride, _ => UpdateShortcutHandle(handle));

                UpdateShortcutHandle(handle);

                suffixBox.Append(captureButton);
                suffixBox.Append(clearButton);
                suffixBox.Append(resetButton);
                row.AddSuffix(suffixBox);
                group.Add(row);
            }

            KeybindsPage.Add(group);
            _shortcutGroups.Add(group);
        }
    }

    private void UpdateShortcutHandle(ShortcutRowHandle handle)
    {
        var isCapturing = string.Equals(_capturingCommandId, handle.Command.Id, StringComparison.Ordinal);
        if (isCapturing)
        {
            handle.StatusLabel.SetText("Press shortcut… (click to cancel)");
            handle.StatusLabel.RemoveCssClass("dim-label");
            handle.CaptureButton.Child = handle.StatusLabel;
            handle.CaptureButton.AddCssClass("suggested-action");
            handle.CaptureButton.RemoveCssClass("flat");
        }
        else
        {
            handle.CaptureButton.RemoveCssClass("suggested-action");
            handle.CaptureButton.AddCssClass("flat");
            var display = handle.Command.DisplayAccelerators;
            if (!string.IsNullOrWhiteSpace(display))
            {
                handle.ShortcutLabel.Accelerator = display;
                handle.CaptureButton.Child = handle.ShortcutLabel;
            }
            else
            {
                handle.StatusLabel.SetText("Unassigned");
                handle.StatusLabel.AddCssClass("dim-label");
                handle.CaptureButton.Child = handle.StatusLabel;
            }
        }

        handle.ClearButton.Sensitive = !string.IsNullOrWhiteSpace(handle.Command.EffectiveShortcut);
        handle.ResetButton.Sensitive = handle.Command.HasOverride;
    }

    private void ToggleCapture(string commandId)
    {
        if (string.Equals(_capturingCommandId, commandId, StringComparison.Ordinal))
        {
            CancelCapture();
            return;
        }

        CancelCapture();
        _capturingCommandId = commandId;
        if (_shortcutRowHandles.TryGetValue(commandId, out var handle))
        {
            UpdateShortcutHandle(handle);
            handle.CaptureButton.GrabFocus();
        }
    }

    private void CancelCapture()
    {
        if (_capturingCommandId is not { } previous)
            return;

        _capturingCommandId = null;
        if (_shortcutRowHandles.TryGetValue(previous, out var handle))
            UpdateShortcutHandle(handle);
    }

    private bool OnKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (_capturingCommandId is not { } commandId || Commands is not { } registry)
            return false;

        if (IsModifierOnlyKeyval(args.Keyval))
            return true;

        var trigger = FormatCapturedTrigger(args.Keyval, args.State);
        if (string.IsNullOrWhiteSpace(trigger))
            return true;

        var result = registry.TrySetShortcut(commandId, trigger, false);
        CancelCapture();

        if (!result.Succeeded)
        {
            var conflictNames = result.Conflicts
                .Select(static c => c.ConflictingCommand.Title ?? c.ConflictingCommand.Id)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var message = conflictNames.Length > 0
                ? $"Shortcut already assigned to {string.Join(", ", conflictNames)}."
                : result.ErrorMessage ?? "Could not assign shortcut.";
            Root.AddToast(Toast.New(message));
        }

        UpdateResetAllSensitivity(registry);
        return true;
    }

    private void UpdateResetAllSensitivity(CommandRegistry registry)
    {
        ResetAllShortcutsButton.Sensitive = registry.Commands.Any(static c => c.HasOverride);
    }

    private void OnOpenShortcutsDialogClicked()
    {
        Root.PresentShortcutsDialog(Context);
    }

    private void OnResetAllShortcutsClicked()
    {
        CancelCapture();
        if (Commands is not { } registry)
            return;

        registry.ResetAllShortcuts();
        foreach (var handle in _shortcutRowHandles.Values)
            UpdateShortcutHandle(handle);
        UpdateResetAllSensitivity(registry);
        Root.AddToast(Toast.New("All shortcuts restored to defaults."));
    }

    private static bool IsModifierOnlyKeyval(uint keyval)
    {
        return keyval is
            Constants.KEY_Shift_L or Constants.KEY_Shift_R or
            Constants.KEY_Control_L or Constants.KEY_Control_R or
            Constants.KEY_Alt_L or Constants.KEY_Alt_R or
            Constants.KEY_Meta_L or Constants.KEY_Meta_R or
            Constants.KEY_Super_L or Constants.KEY_Super_R or
            Constants.KEY_Hyper_L or Constants.KEY_Hyper_R or
            Constants.KEY_ISO_Level3_Shift or Constants.KEY_ISO_Level5_Shift or
            Constants.KEY_Caps_Lock or Constants.KEY_Num_Lock or Constants.KEY_Scroll_Lock;
    }

    private static string? FormatCapturedTrigger(uint keyval, ModifierType state)
    {
        var defaultModMask = Gtk.Functions.AcceleratorGetDefaultModMask();
        var mods = state & defaultModMask;

        // If Shift produced a distinct punctuation keyval (e.g. '<', '>', '?', '{', '}'),
        // drop the redundant ShiftMask when no other modifier is held so GTK triggers match cleanly.
        if (mods == ModifierType.ShiftMask && !IsAsciiLetter(keyval))
            mods = 0;
        else if ((mods & ModifierType.ShiftMask) == 0) keyval = Functions.KeyvalToLower(keyval);

        var accel = Gtk.Functions.AcceleratorName(keyval, mods);
        if (!string.IsNullOrWhiteSpace(accel))
            return accel;

        var lowered = Functions.KeyvalToLower(keyval);
        return lowered == 0 ? null : Functions.KeyvalName(lowered);
    }

    private static bool IsAsciiLetter(uint keyval)
    {
        return keyval is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
    }

    private void ApplyEditorState(PreferencesEditorState state)
    {
        _loading = true;
        try
        {
            SetComboSelectedIfChanged(ThemeRow, (uint)state.Theme);
            SetComboSelectedIfChanged(QualityRow, (uint)Math.Max(0, VideoQualityChoices.IndexOf(state.VideoQuality)));
            SetComboSelectedIfChanged(PreferredCodecRow, (uint)state.PreferredCodec);
            SetComboSelectedIfChanged(PlaybackBackendRow,
                state.PlaybackBackend == PlaybackBackendKind.Embedded ? 1u : 0u);
            SetSwitchActiveIfChanged(FullscreenRow, state.OpenInFullscreen);
            SetSwitchActiveIfChanged(AutoAdvanceNextVideoRow, state.AutoAdvanceNextVideo);
            SetSwitchActiveIfChanged(DisableExperimentalFastStartupRow, state.DisableExperimentalFastStartup);
            SetEntryTextIfChanged(YtdlpPathRow, state.YtDlpExecutablePath);
            SetEntryTextIfChanged(MpvPathRow, state.MpvExecutablePath);
            SetEntryTextIfChanged(SubtitleLanguageRow, state.PreferredSubtitleLanguage);
            SetEntryTextIfChanged(YoutubeLanguageRow, state.YouTubeLanguage);
            SetSwitchActiveIfChanged(YoutubePlaybackTelemetryRow, state.YouTubePlaybackTelemetryEnabled);
            SetSwitchActiveIfChanged(DiscordRichPresenceRow, state.DiscordRichPresenceEnabled);
            SetSwitchActiveIfChanged(RydEnabledRow, state.RydEnabled);
            SetSwitchActiveIfChanged(SponsorblockAutoSkipRow, state.SponsorBlockAutoSkipEnabled);
            SetSwitchActiveIfChanged(SponsorblockDisplayRow, state.SponsorBlockSegmentDisplayEnabled);
            SetSwitchActiveIfChanged(ResumePlaybackAutomaticallyRow, state.ResumePlaybackAutomatically);
            SetSwitchActiveIfChanged(ResumePlaybackOnDemandRow, state.ResumePlaybackOnDemand);
            SetSwitchActiveIfChanged(ShortcutOsdEnabledRow, state.ShortcutOsdEnabled);

            foreach (var (category, row) in _sponsorBlockCategoryRows)
                SetSwitchActiveIfChanged(row, state.SponsorBlockCategories.Contains(category, StringComparer.Ordinal));

            _libraryDirectory = state.LibraryDirectory;
            LibraryFolderRow.Subtitle = state.LibraryDirectory;
            LibraryFolderResetButton.Sensitive = !string.Equals(
                state.LibraryDirectory,
                AppPreferences.GetDefaultLibraryDirectory(),
                StringComparison.Ordinal);

            if (Math.Abs(MaxConcurrentDownloadsRow.GetValue() - state.MaxConcurrentDownloads) > 0.001)
                MaxConcurrentDownloadsRow.SetValue(state.MaxConcurrentDownloads);

            SetSwitchActiveIfChanged(ShowCustomDownloadRow, state.ShowCustomDownloadOption);
            RebuildPresetRows(state.DownloadPresets);
            UpdatePathStatus();
        }
        finally
        {
            _loading = false;
        }
    }

    private static void SetComboSelectedIfChanged(ComboRow row, uint selected)
    {
        if (row.Selected != selected)
            row.Selected = selected;
    }

    private static void SetSwitchActiveIfChanged(SwitchRow row, bool active)
    {
        if (row.Active != active)
            row.Active = active;
    }

    private static void SetEntryTextIfChanged(EntryRow row, string value)
    {
        var editable = (Editable)row;
        if (!string.Equals(editable.GetText(), value, StringComparison.Ordinal))
            editable.SetText(value);
    }

    private static ThemeMode GetSelectedTheme(uint selected)
    {
        return selected <= (uint)ThemeMode.Dark ? (ThemeMode)selected : ThemeMode.System;
    }

    private static PreferredVideoCodec GetSelectedCodec(uint selected)
    {
        return selected <= (uint)PreferredVideoCodec.H264 ? (PreferredVideoCodec)selected : PreferredVideoCodec.Any;
    }

    private void OnRowNotify()
    {
        if (IsRetired || !_initialized || _loading)
            return;
        Save();
    }

    private void OnResumeAutomaticallyNotify()
    {
        if (IsRetired || !_initialized || _loading)
            return;
        Save(PreferencesMutuallyExclusiveOption.ResumePlaybackAutomatically);
    }

    private void OnResumeOnDemandNotify()
    {
        if (IsRetired || !_initialized || _loading)
            return;
        Save(PreferencesMutuallyExclusiveOption.ResumePlaybackOnDemand);
    }

    private void OnRowChanged()
    {
        if (IsRetired || !_initialized || _loading)
            return;
        Save();
    }

    private void Save(PreferencesMutuallyExclusiveOption? changedOption = null)
    {
        var result = _viewModel.Save(CreateEditorState(), changedOption);
        ApplyEditorState(result.State);
        if (result.Succeeded)
            return;

        var message = result.ErrorMessage ?? PreferencesViewModel.PersistenceErrorMessage;
        Logger.Warning("Failed to persist preferences: {Error}", message);
        Root.AddToast(Toast.New(message));
        notifications?.ShowToast(message);
    }

    private void UpdatePathStatus()
    {
        var ytDlpPath = ((Editable)YtdlpPathRow).GetText();
        var mpvPath = ((Editable)MpvPathRow).GetText();
        if (string.Equals(_lastValidatedYtDlpPath, ytDlpPath, StringComparison.Ordinal) &&
            string.Equals(_lastValidatedMpvPath, mpvPath, StringComparison.Ordinal))
            return;

        _lastValidatedYtDlpPath = ytDlpPath;
        _lastValidatedMpvPath = mpvPath;
        _pathValidation?.Trigger((ytDlpPath, mpvPath));
    }

    private static void SetPathStatus(ActionRow row, Label label, ExecutablePathStatus status)
    {
        row.SetSubtitle(status.Detail);
        label.SetLabel(status.Found ? "Found" : "Not found");
        label.RemoveCssClass("success");
        label.RemoveCssClass("error");
        label.AddCssClass(status.Found ? "success" : "error");
    }

    private Task OnBrowseYtDlpClicked(CancellationToken ct)
    {
        return BrowseForExecutableAsync("Choose yt-dlp executable",
            path => ((Editable)YtdlpPathRow).SetText(path), ct);
    }

    private Task OnBrowseMpvClicked(CancellationToken ct)
    {
        return BrowseForExecutableAsync("Choose mpv executable",
            path => ((Editable)MpvPathRow).SetText(path), ct);
    }

    private async Task BrowseForExecutableAsync(string title, Action<string> applyPath, CancellationToken ct)
    {
        try
        {
            var file = await Files.OpenAsync(new FileOpenOptions
            {
                Title = title,
                AcceptLabel = "Open"
            }, ct);
            var path = file?.GetPath();
            if (string.IsNullOrWhiteSpace(path) || IsRetired)
                return;

            applyPath(path);
            Save();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to choose executable path");
        }
    }

    private PreferencesEditorState CreateEditorState()
    {
        var currentShortcuts = preferencesService.GetPreferences().Shortcuts;
        return _viewModel.EditorState with
        {
            Theme = GetSelectedTheme(ThemeRow.Selected),
            VideoQuality = VideoQualityChoices.FromIndex(QualityRow.Selected),
            PreferredCodec = GetSelectedCodec(PreferredCodecRow.Selected),
            YtDlpExecutablePath = ((Editable)YtdlpPathRow).GetText(),
            MpvExecutablePath = ((Editable)MpvPathRow).GetText(),
            PlaybackBackend = PlaybackBackendRow.Selected == 1
                ? PlaybackBackendKind.Embedded
                : PlaybackBackendKind.ExternalMpv,
            OpenInFullscreen = FullscreenRow.Active,
            PreferredSubtitleLanguage = ((Editable)SubtitleLanguageRow).GetText(),
            YouTubeLanguage = ((Editable)YoutubeLanguageRow).GetText(),
            AutoAdvanceNextVideo = AutoAdvanceNextVideoRow.Active,
            DisableExperimentalFastStartup = DisableExperimentalFastStartupRow.Active,
            YouTubePlaybackTelemetryEnabled = YoutubePlaybackTelemetryRow.Active,
            DiscordRichPresenceEnabled = DiscordRichPresenceRow.Active,
            RydEnabled = RydEnabledRow.Active,
            SponsorBlockAutoSkipEnabled = SponsorblockAutoSkipRow.Active,
            SponsorBlockSegmentDisplayEnabled = SponsorblockDisplayRow.Active,
            ResumePlaybackAutomatically = ResumePlaybackAutomaticallyRow.Active,
            ResumePlaybackOnDemand = ResumePlaybackOnDemandRow.Active,
            ShortcutOsdEnabled = ShortcutOsdEnabledRow.Active,
            Shortcuts = currentShortcuts,
            SponsorBlockCategories =
            [
                .. _sponsorBlockCategoryRows
                    .Where(pair => pair.Value.Active)
                    .Select(pair => pair.Key)
            ],
            LibraryDirectory = _libraryDirectory,
            MaxConcurrentDownloads = Math.Clamp((int)Math.Round(MaxConcurrentDownloadsRow.GetValue()),
                AppPreferences.MinConcurrentDownloads, AppPreferences.MaxConcurrentDownloadsLimit),
            ShowCustomDownloadOption = ShowCustomDownloadRow.Active
        };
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
            emptyRow.Subtitle = "Add a preset here or click “Save as preset…” in the download dialog";
            emptyRow.Sensitive = false;
            DownloadPresetsGroup.Add(emptyRow);
            _presetRows.Add(emptyRow);
            return;
        }

        foreach (var preset in presets)
        {
            var row = ActionRow.New();
            row.Title = preset.Name;
            row.Subtitle = preset.Options.FormatSummary();

            var editBtn = Button.NewFromIconName("document-edit-symbolic");
            editBtn.TooltipText = "Edit preset";
            editBtn.Valign = Align.Center;
            editBtn.AddCssClass("flat");
            editBtn.AddCssClass("square");
            editBtn.OnClicked += (_, _) => OpenPresetEditorAsync(preset).FireAndForget(Logger);

            var deleteBtn = Button.NewFromIconName("user-trash-symbolic");
            deleteBtn.TooltipText = "Delete preset";
            deleteBtn.Valign = Align.Center;
            deleteBtn.AddCssClass("flat");
            deleteBtn.AddCssClass("square");
            deleteBtn.OnClicked += (_, _) => DeletePreset(preset.Id);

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
            var folder = await Files.SelectFolderAsync(new FolderPickerOptions
            {
                Title = "Choose Library folder",
                AcceptLabel = "Select",
                InitialFolderPath = Directory.Exists(_libraryDirectory) ? _libraryDirectory : null
            }, ct);
            var path = folder?.GetPath();
            if (string.IsNullOrWhiteSpace(path) || IsRetired)
                return;

            _libraryDirectory = path;
            Save();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to select Library folder");
        }
    }

    private void OnResetLibraryFolderClicked()
    {
        _libraryDirectory = AppPreferences.GetDefaultLibraryDirectory();
        Save();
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

        var list = new List<DownloadPreset>(_viewModel.EditorState.DownloadPresets);
        var idx = list.FindIndex(p => string.Equals(p.Id, saved.Id, StringComparison.Ordinal));
        if (idx >= 0)
            list[idx] = saved;
        else
            list.Add(saved);

        var nextState = CreateEditorState() with
        {
            DownloadPresets = new EquatableArray<DownloadPreset>([.. list])
        };
        var saveResult = _viewModel.Save(nextState);
        ApplyEditorState(saveResult.State);
    }

    private void DeletePreset(string presetId)
    {
        var list = _viewModel.EditorState.DownloadPresets
            .Where(p => !string.Equals(p.Id, presetId, StringComparison.Ordinal))
            .ToArray();
        var nextState = CreateEditorState() with
        {
            DownloadPresets = new EquatableArray<DownloadPreset>(list)
        };
        var result = _viewModel.Save(nextState);
        ApplyEditorState(result.State);
    }

    private sealed record ShortcutRowHandle(
        CommandDefinition Command,
        Button CaptureButton,
        ShortcutLabel ShortcutLabel,
        Label StatusLabel,
        Button ClearButton,
        Button ResetButton);
}