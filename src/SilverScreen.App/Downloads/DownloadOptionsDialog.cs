using Adw;
using Giral;
using Giral.Adwaita;
using Gtk;
using Serilog;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using AlertDialog = Adw.AlertDialog;
using Dialog = Adw.Dialog;

namespace SilverScreen.Downloads;

[View]
public sealed partial class DownloadOptionsDialog(
    DownloadOptionsRequest request,
    DialogTicket<DownloadOptionsResult> ticket,
    IPreferencesService preferencesService,
    INotificationService? notifications = null)
    : View<Dialog>
{
    private static readonly ILogger Logger = Log.ForContext<DownloadOptionsDialog>();
    private static readonly VideoQuality[] QualityChoices = [.. VideoQualities.All];

    private static readonly PreferredVideoCodec[] CodecChoices =
        [PreferredVideoCodec.Any, PreferredVideoCodec.Av1, PreferredVideoCodec.Vp9, PreferredVideoCodec.H264];

    private static readonly DownloadSubtitleMode[] SubtitleChoices =
        [DownloadSubtitleMode.None, DownloadSubtitleMode.Embedded, DownloadSubtitleMode.Sidecar];

    private static readonly SponsorBlockDownloadMode[] SponsorBlockChoices =
        [SponsorBlockDownloadMode.MarkAsChapters, SponsorBlockDownloadMode.Strip, SponsorBlockDownloadMode.Off];

    private IReadOnlyList<DownloadContainerFormat> _activeContainers = DownloadContainerFormats.VideoContainers;
    private string? _customFolderPath;
    private bool _loading;

    protected override void OnInitialized()
    {
        var qualityModel = (StringList)QualityRow.Model;
        qualityModel.Splice(0, qualityModel.GetNItems(),
            Array.ConvertAll(QualityChoices, static q => q.ToPersistedString()));

        var prefs = preferencesService.GetPreferences();
        var initialOptions = request.InitialOptions
                             ?? request.EditingPreset?.Options
                             ?? new DownloadOptions
                             {
                                 Quality = prefs.Quality,
                                 PreferredCodec = prefs.PreferredCodec,
                                 SubtitleLanguage = prefs.PreferredSubtitleLanguage
                             };

        ConfigureMode();
        ApplyOptions(initialOptions);
    }

    private void ConfigureMode()
    {
        if (request.IsPresetEditor)
        {
            Root.Title = string.IsNullOrWhiteSpace(request.EditingPreset?.Id)
                ? "New Download Preset"
                : "Edit Download Preset";
            ConfirmButton.Label = "Save";
            PresetNameGroup.Visible = true;
            ((Editable)PresetNameRow).SetText(request.EditingPreset?.Name ?? string.Empty);
            SavePresetFooter.Visible = false;
            TargetSummaryLabel.Visible = false;
        }
        else if (request.Playlist is { } playlist)
        {
            Root.Title = "Download Playlist";
            ConfirmButton.Label = "Download Playlist";
            PresetNameGroup.Visible = false;
            SavePresetFooter.Visible = true;
            TargetSummaryLabel.Visible = true;
            var countLabel = playlist.ItemCount switch
            {
                null => null,
                1 => "1 video",
                var n => $"{n:N0} videos"
            };
            TargetSummaryLabel.SetText(countLabel is null
                ? playlist.Title
                : $"{playlist.Title} · {countLabel}");
        }
        else
        {
            var count = request.Videos.Count;
            Root.Title = count == 1 ? "Download Video" : $"Download {count} Videos";
            ConfirmButton.Label = count == 1 ? "Download" : $"Download {count}";
            PresetNameGroup.Visible = false;
            SavePresetFooter.Visible = true;
            TargetSummaryLabel.Visible = count > 0;
            TargetSummaryLabel.SetText(count == 1
                ? request.Videos[0].Title
                : $"Batch download for {count} videos in Watch Queue");
        }
    }

    private void ApplyOptions(DownloadOptions options)
    {
        _loading = true;
        try
        {
            _customFolderPath = options.CustomFolderPath;
            DestinationRow.Selected = options.DestinationKind == DownloadDestinationKind.CustomFolder ? 1u : 0u;
            UpdateCustomFolderDisplay();

            MediaModeRow.Selected = options.MediaMode == DownloadMediaMode.AudioOnly ? 1u : 0u;
            QualityRow.Selected = IndexOf(QualityChoices, options.Quality);
            CodecRow.Selected = IndexOf(CodecChoices, options.PreferredCodec);

            RefreshContainerChoices(options.MediaMode, options.Container);

            SubtitleModeRow.Selected = IndexOf(SubtitleChoices, options.SubtitleMode);
            ((Editable)SubtitleLangRow).SetText(options.SubtitleLanguage);

            EmbedMetadataRow.Active = options.EmbedMetadata;
            EmbedThumbnailRow.Active = options.EmbedThumbnail;
            SponsorblockRow.Selected = IndexOf(SponsorBlockChoices, options.SponsorBlockMode);

            UpdateDynamicVisibility();
            UpdateConfirmSensitivity();
        }
        finally
        {
            _loading = false;
        }
    }

    private void RefreshContainerChoices(DownloadMediaMode mode, DownloadContainerFormat desired)
    {
        _activeContainers = DownloadContainerFormats.GetForMode(mode);
        var labels = _activeContainers.Select(static c => c.ToDisplayString()).ToArray();
        var model = (StringList)ContainerRow.Model;
        model.Splice(0, model.GetNItems(), labels);

        var normalized = desired.NormalizeForMode(mode);
        var idx = -1;
        for (var i = 0; i < _activeContainers.Count; i++)
            if (_activeContainers[i] == normalized)
            {
                idx = i;
                break;
            }

        ContainerRow.Selected = (uint)Math.Max(0, idx);
    }

    private void UpdateDynamicVisibility()
    {
        var isCustomDest = DestinationRow.Selected == 1;
        var isAudioOnly = MediaModeRow.Selected == 1;
        var hasSubtitles = SubtitleModeRow.Selected != 0;

        CustomFolderRow.Visible = isCustomDest;
        // SponsorBlock download processing only applies when downloading to an external folder.
        // Library downloads index segments directly in SilverScreen's database.
        SponsorblockGroup.Visible = isCustomDest;

        QualityRow.Visible = !isAudioOnly;
        CodecRow.Visible = !isAudioOnly;
        SubtitleLangRow.Visible = hasSubtitles;

        var selectedContainer = GetSelectedContainer();
        var thumbUnsupported = (!isAudioOnly && selectedContainer == DownloadContainerFormat.Webm) ||
                               (isAudioOnly && selectedContainer == DownloadContainerFormat.Opus);
        EmbedThumbnailRow.Sensitive = !thumbUnsupported;
        EmbedThumbnailRow.Subtitle = thumbUnsupported
            ? isAudioOnly
                ? "Not supported in Opus audio containers"
                : "Not supported in WebM video containers"
            : string.Empty;
    }

    private void UpdateCustomFolderDisplay()
    {
        CustomFolderRow.Subtitle = string.IsNullOrWhiteSpace(_customFolderPath)
            ? "No folder selected"
            : _customFolderPath;
    }

    private void UpdateConfirmSensitivity()
    {
        var destOk = DestinationRow.Selected == 0 || !string.IsNullOrWhiteSpace(_customFolderPath);
        var nameOk = !request.IsPresetEditor || !string.IsNullOrWhiteSpace(((Editable)PresetNameRow).GetText());
        ConfirmButton.Sensitive = destOk && nameOk;
        SavePresetButton.Sensitive = destOk;
    }

    private DownloadContainerFormat GetSelectedContainer()
    {
        var idx = (int)ContainerRow.Selected;
        return idx >= 0 && idx < _activeContainers.Count
            ? _activeContainers[idx]
            : DownloadContainerFormat.Auto;
    }

    private DownloadOptions BuildOptions()
    {
        var dest = DestinationRow.Selected == 1
            ? DownloadDestinationKind.CustomFolder
            : DownloadDestinationKind.Library;
        var mode = MediaModeRow.Selected == 1
            ? DownloadMediaMode.AudioOnly
            : DownloadMediaMode.VideoAndAudio;

        return new DownloadOptions
        {
            DestinationKind = dest,
            CustomFolderPath = dest == DownloadDestinationKind.CustomFolder ? _customFolderPath : null,
            MediaMode = mode,
            Quality = AtIndex(QualityChoices, QualityRow.Selected, VideoQuality.Best),
            PreferredCodec = AtIndex(CodecChoices, CodecRow.Selected, PreferredVideoCodec.Any),
            Container = GetSelectedContainer(),
            SubtitleMode = AtIndex(SubtitleChoices, SubtitleModeRow.Selected, DownloadSubtitleMode.None),
            SubtitleLanguage = ((Editable)SubtitleLangRow).GetText(),
            EmbedMetadata = EmbedMetadataRow.Active,
            EmbedThumbnail = EmbedThumbnailRow.Active,
            SponsorBlockMode = AtIndex(SponsorBlockChoices, SponsorblockRow.Selected,
                SponsorBlockDownloadMode.MarkAsChapters)
        }.Normalized();
    }

    private static uint IndexOf<T>(T[] choices, T value)
    {
        return (uint)Math.Max(0, Array.IndexOf(choices, value));
    }

    private static T AtIndex<T>(T[] choices, uint index, T fallback)
    {
        return index < choices.Length ? choices[(int)index] : fallback;
    }

    private void OnPresetNameChanged()
    {
        if (!_loading)
            UpdateConfirmSensitivity();
    }

    private void OnDestinationChanged()
    {
        if (_loading)
            return;
        UpdateDynamicVisibility();
        UpdateConfirmSensitivity();
    }

    private void OnMediaModeChanged()
    {
        if (_loading)
            return;
        var mode = MediaModeRow.Selected == 1
            ? DownloadMediaMode.AudioOnly
            : DownloadMediaMode.VideoAndAudio;
        _loading = true;
        try
        {
            RefreshContainerChoices(mode, DownloadContainerFormat.Auto);
        }
        finally
        {
            _loading = false;
        }

        UpdateDynamicVisibility();
    }

    private void OnContainerChanged()
    {
        if (!_loading)
            UpdateDynamicVisibility();
    }

    private void OnSubtitleModeChanged()
    {
        if (!_loading)
            UpdateDynamicVisibility();
    }

    private async Task OnBrowseFolderClicked(CancellationToken ct)
    {
        try
        {
            var folder = await Files.SelectFolderAsync(new FolderPickerOptions
            {
                Title = "Choose download folder",
                AcceptLabel = "Select",
                InitialFolderPath = Directory.Exists(_customFolderPath) ? _customFolderPath : null
            }, ct);

            var path = folder?.GetPath();
            if (string.IsNullOrWhiteSpace(path) || IsRetired)
                return;

            _customFolderPath = path;
            UpdateCustomFolderDisplay();
            UpdateConfirmSensitivity();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to select download folder");
        }
    }

    private void OnSaveAsPresetClicked()
    {
        var options = BuildOptions();
        var prompt = AlertDialog.New("Save Download Preset", "Give this set of download options a short name.");
        prompt.AddResponse("cancel", "Cancel");
        prompt.AddResponse("save", "Save");
        prompt.SetResponseAppearance("save", ResponseAppearance.Suggested);
        prompt.DefaultResponse = "save";
        prompt.CloseResponse = "cancel";

        var entry = Entry.New();
        entry.PlaceholderText = "e.g. 1080p Library or Audio MP3";
        entry.SetActivatesDefault(true);
        prompt.ExtraChild = entry;

        prompt.OnResponse += (_, responseArgs) =>
        {
            if (!string.Equals(responseArgs.Response, "save", StringComparison.Ordinal))
                return;

            var name = entry.GetText().Trim();
            if (string.IsNullOrWhiteSpace(name))
                return;

            var prefs = preferencesService.GetPreferences();
            var preset = new DownloadPreset(Guid.NewGuid().ToString("N"), name, options);
            var updated = new List<DownloadPreset>(prefs.DownloadPresets) { preset };
            preferencesService.SavePreferences(prefs with
            {
                DownloadPresets = [.. updated]
            });
            notifications?.ShowToast($"Saved preset “{name}”");
        };

        prompt.Present(Root);
    }

    private void OnCancelClicked()
    {
        ticket.Close();
    }

    private void OnConfirmClicked()
    {
        var options = BuildOptions();
        if (request.IsPresetEditor)
        {
            var name = ((Editable)PresetNameRow).GetText().Trim();
            if (string.IsNullOrWhiteSpace(name))
                return;

            var id = string.IsNullOrWhiteSpace(request.EditingPreset?.Id)
                ? Guid.NewGuid().ToString("N")
                : request.EditingPreset.Id;
            ticket.Complete(new DownloadOptionsResult(options, new DownloadPreset(id, name, options)));
            return;
        }

        ticket.Complete(new DownloadOptionsResult(options));
    }
}