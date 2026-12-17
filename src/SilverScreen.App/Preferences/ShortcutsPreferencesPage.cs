using Adw;
using Giral;
using Giral.Adwaita;
using Gtk;
using ShortcutLabel = Adw.ShortcutLabel;

namespace SilverScreen.Preferences;

[View]
public sealed partial class ShortcutsPreferencesPage(PreferencesViewModel viewModel)
    : View<PreferencesPage, PreferencesViewModel>(viewModel)
{
    private readonly List<ShortcutCategorySection> _sections = [];

    public event Action<string>? ToastRequested;

    protected override void OnViewModelBound()
    {
        Bind(ShortcutOsdEnabledRow, r => r.Active)
            .From(vm => vm.ShortcutOsdEnabled)
            .TwoWay();

        BuildShortcutGroups();
    }

    private void BuildShortcutGroups()
    {
        if (Commands is not { } registry)
            return;

        RebuildShortcutRows(registry);

        registry.ShortcutChanged += OnRegistryChanged;
        Lifetime.OnRetire(() => registry.ShortcutChanged -= OnRegistryChanged);
        UpdateResetAllSensitivity(registry);
        return;

        void OnRegistryChanged(object? sender, EventArgs args)
        {
            ViewAsync.Post(() =>
            {
                if (!IsRetired)
                    UpdateResetAllSensitivity(registry);
            });
        }
    }

    private void RebuildShortcutRows(CommandRegistry registry)
    {
        foreach (var section in _sections)
            Root.Remove(section.Group);
        _sections.Clear();

        var grouped = registry.Commands
            .Where(static c => (c.Remappable || c.VisibleInOverview) && !string.IsNullOrWhiteSpace(c.Title))
            .GroupBy(static c => string.IsNullOrWhiteSpace(c.Category) ? "General" : c.Category!)
            .OrderBy(static g => g.Min(static c => c.CategoryOrder))
            .ThenBy(static g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var category in grouped)
        {
            var group = PreferencesGroup.New();
            group.Title = category.Key;
            var entries = new List<ShortcutRowEntry>();

            foreach (var cmd in category
                         .OrderBy(static c => c.Order)
                         .ThenBy(static c => c.Title, StringComparer.OrdinalIgnoreCase))
            {
                var captured = cmd;
                var row = ActionRow.New();
                row.Title = captured.Title!;
                if (!string.IsNullOrWhiteSpace(captured.Description))
                    row.Subtitle = captured.Description;

                var suffixBox = Box.New(Orientation.Horizontal, 6);
                suffixBox.Valign = Align.Center;

                var shortcutLabel = ShortcutLabel.New(captured.DisplayAccelerators);
                shortcutLabel.Valign = Align.Center;

                var disabledLabel = Label.New("Disabled");
                disabledLabel.Valign = Align.Center;
                disabledLabel.AddCssClass("dim-label");

                var resetButton = Button.NewFromIconName("edit-undo-symbolic");
                resetButton.Valign = Align.Center;
                resetButton.TooltipText = "Reset to default";
                resetButton.AddCssClass("flat");
                resetButton.AddCssClass("circular");

                var entry = new ShortcutRowEntry(captured, row, shortcutLabel, disabledLabel, resetButton);
                entries.Add(entry);

                if (captured.Remappable)
                {
                    row.Activatable = true;
                    row.TooltipText = "Click to change shortcut";
                    row.OnActivated += (_, _) => OpenCaptureDialog(captured);
                    resetButton.OnClicked += (_, _) =>
                    {
                        registry.ResetShortcut(captured.Id);
                        UpdateRowVisual(entry);
                        UpdateResetAllSensitivity(registry);
                    };
                }
                else
                {
                    resetButton.Visible = false;
                }

                var cmdBindings = ViewBindings.For(captured);
                cmdBindings.Observe(static c => c.DisplayAccelerators, _ => UpdateRowVisual(entry));
                cmdBindings.Observe(static c => c.HasOverride, _ => UpdateRowVisual(entry));

                UpdateRowVisual(entry);

                suffixBox.Append(shortcutLabel);
                suffixBox.Append(disabledLabel);
                suffixBox.Append(resetButton);
                row.AddSuffix(suffixBox);
                group.Add(row);
            }

            Root.Add(group);
            _sections.Add(new ShortcutCategorySection(category.Key, group, entries));
        }

        ApplyFilter();
    }

    private static void UpdateRowVisual(ShortcutRowEntry entry)
    {
        var display = entry.Command.DisplayAccelerators;
        var hasShortcut = !string.IsNullOrWhiteSpace(display);

        if (hasShortcut)
            entry.ShortcutLabel.Accelerator = display;

        entry.ShortcutLabel.Visible = hasShortcut;
        entry.DisabledLabel.Visible = !hasShortcut;
        entry.ResetButton.Visible = entry.Command.Remappable && entry.Command.HasOverride;
    }

    private void OpenCaptureDialog(CommandDefinition command)
    {
        Root.PresentDialog<ShortcutCaptureDialog, ShortcutCaptureRequest>(
            Context,
            new ShortcutCaptureRequest(command));
    }

    private void UpdateResetAllSensitivity(CommandRegistry registry)
    {
        ResetAllShortcutsButton.Sensitive = registry.Commands.Any(static c => c.HasOverride);
    }

    private void OnResetAllShortcutsClicked()
    {
        if (Commands is not { } registry)
            return;

        registry.ResetAllShortcuts();
        foreach (var section in _sections)
            foreach (var entry in section.Entries)
                UpdateRowVisual(entry);

        UpdateResetAllSensitivity(registry);
        ToastRequested?.Invoke("All shortcuts restored to defaults.");
    }

    private void OnFilterChanged()
    {
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = FilterEntry.GetText().Trim();
        var hasQuery = !string.IsNullOrEmpty(query);

        foreach (var section in _sections)
        {
            var categoryMatches = hasQuery &&
                                  section.Category.Contains(query, StringComparison.OrdinalIgnoreCase);
            var anyVisible = false;

            foreach (var entry in section.Entries)
            {
                var visible = !hasQuery || categoryMatches || MatchesEntry(entry.Command, query);
                entry.Row.Visible = visible;
                if (visible)
                    anyVisible = true;
            }

            section.Group.Visible = anyVisible;
        }
    }

    private static bool MatchesEntry(CommandDefinition command, string query)
    {
        return (command.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
               || (command.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
               || (command.DisplayAccelerators?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private sealed record ShortcutCategorySection(
        string Category,
        PreferencesGroup Group,
        IReadOnlyList<ShortcutRowEntry> Entries);

    private sealed record ShortcutRowEntry(
        CommandDefinition Command,
        ActionRow Row,
        ShortcutLabel ShortcutLabel,
        Label DisabledLabel,
        Button ResetButton);
}
