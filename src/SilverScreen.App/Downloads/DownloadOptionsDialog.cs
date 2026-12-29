using Adw;
using Giral;
using Giral.Adwaita;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using AlertDialog = Adw.AlertDialog;
using Dialog = Adw.Dialog;

namespace SilverScreen.Downloads;

[View]
public sealed partial class DownloadOptionsDialog(
    DownloadOptionsRequest request,
    DialogTicket<DownloadOptionsResult> ticket,
    IPreferencesService preferencesService,
    IYouTubeMediaResolver? mediaResolver = null,
    ILibraryService? libraryService = null,
    IDownloadService? downloadService = null,
    IOfflineModeService? offlineMode = null,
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

    private readonly HashSet<string> _selectedQualities = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedAudioKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedSubtitleKeys = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<DownloadContainerFormat> _activeContainers = DownloadContainerFormats.VideoContainers;
    private AvailableVideoTracks? _availableTracks;
    private string? _customFolderPath;
    private bool _loading;

    private bool IsSingleVideoMode =>
        !request.IsPresetEditor && request.Playlist is null && request.Videos.Count == 1;

    private VideoSummary? SingleVideo => IsSingleVideoMode ? request.Videos[0] : null;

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
                                 SubtitleLanguage = prefs.PreferredSubtitleLanguage,
                                 StyledSubtitles = true
                             };

        _availableTracks = request.InitialAvailableTracks;

        if (request.IsManageOffline)
        {
            if (libraryService is not null)
                libraryService.LibraryChanged += OnExternalStateChanged;
            if (downloadService is not null)
                downloadService.JobsChanged += OnExternalStateChanged;
            Lifetime.OnRetire(() =>
            {
                if (libraryService is not null)
                    libraryService.LibraryChanged -= OnExternalStateChanged;
                if (downloadService is not null)
                    downloadService.JobsChanged -= OnExternalStateChanged;
            });
        }

        ConfigureMode();
        ApplyOptions(initialOptions);

        if (IsSingleVideoMode)
        {
            if (_availableTracks is not null)
                RebuildDynamicTrackLists();
            else if (offlineMode?.IsOfflineMode != true && mediaResolver is not null && SingleVideo is { } video)
                LoadAvailableTracksAsync(video).FireAndForget(Logger);
            else if (request.IsManageOffline)
                RebuildDynamicTrackLists();
        }
    }

    private void OnExternalStateChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(() =>
        {
            if (!IsRetired && request.IsManageOffline)
                RebuildDynamicTrackLists();
        });
    }

    private async Task LoadAvailableTracksAsync(VideoSummary video)
    {
        if (mediaResolver is null)
            return;

        TracksLoadingBox.Visible = true;
        try
        {
            var tracks = await mediaResolver.GetAvailableTracksAsync(video.Id).ConfigureAwait(false);
            ViewAsync.Post(() =>
            {
                if (IsRetired) return;
                TracksLoadingBox.Visible = false;
                _availableTracks = tracks;
                SeedInitialTrackSelections(tracks);
                RebuildDynamicTrackLists();
            });
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to fetch live tracks for download dialog ({VideoId})", video.Id);
            ViewAsync.Post(() =>
            {
                if (IsRetired) return;
                TracksLoadingBox.Visible = false;
                if (request.IsManageOffline)
                    RebuildDynamicTrackLists();
            });
        }
    }

    private void SeedInitialTrackSelections(AvailableVideoTracks? tracks)
    {
        if (request.IsManageOffline || tracks is null)
            return;

        var prefs = preferencesService.GetPreferences();

        if (_selectedQualities.Count == 0 && tracks.Qualities.Count > 0)
        {
            var prefHeight = prefs.Quality.GetTargetHeight();
            var match = prefHeight is { } h
                ? tracks.Qualities.FirstOrDefault(q => VideoQualities.ParseTargetHeight(q) <= h)
                  ?? tracks.Qualities[0]
                : tracks.Qualities[0];
            _selectedQualities.Add(match);
        }

        if (_selectedAudioKeys.Count == 0 && tracks.AudioTracks.Count > 0)
        {
            var def = tracks.AudioTracks.FirstOrDefault(static a => a.IsDefault)
                      ?? tracks.AudioTracks.FirstOrDefault(static a => !a.IsAutoDubbed)
                      ?? tracks.AudioTracks[0];
            _selectedAudioKeys.Add(LibraryAudioTrack.BuildCanonicalKey(def.TrackId, def.LanguageCode, def.IsAutoDubbed));
        }

        if (_selectedSubtitleKeys.Count == 0 && prefs.SubtitlesEnabled &&
            !string.IsNullOrWhiteSpace(prefs.PreferredSubtitleLanguage))
        {
            var prefLang = prefs.PreferredSubtitleLanguage.Trim();
            var match = tracks.Subtitles.FirstOrDefault(s =>
                            !s.IsAutoGenerated &&
                            string.Equals(s.LanguageCode, prefLang, StringComparison.OrdinalIgnoreCase))
                        ?? tracks.Subtitles.FirstOrDefault(s =>
                            string.Equals(s.LanguageCode, prefLang, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                _selectedSubtitleKeys.Add(LibrarySubtitleTrack.BuildCanonicalKey(match.LanguageCode, match.IsAutoGenerated));
        }
    }

    private void ConfigureMode()
    {
        if (request.IsManageOffline)
        {
            Root.Title = "Manage Offline";
            CancelButton.Label = "Close";
            ConfirmButton.Visible = false;
            PresetNameGroup.Visible = false;
            DestinationGroup.Visible = false;
            FormatGroup.Visible = false;
            SubtitlesGroup.Visible = false;
            SponsorblockGroup.Visible = false;
            SavePresetFooter.Visible = false;
            TargetSummaryLabel.Visible = SingleVideo is not null;
            TargetSummaryLabel.SetText(SingleVideo?.Title ?? string.Empty);
            return;
        }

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
        if (request.IsManageOffline)
            return;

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
            StyledSubtitlesRow.Active = options.StyledSubtitles;
            ((Editable)SubtitleLangRow).SetText(options.SubtitleLanguage);

            EmbedMetadataRow.Active = options.EmbedMetadata;
            EmbedThumbnailRow.Active = options.EmbedThumbnail;
            SponsorblockRow.Selected = IndexOf(SponsorBlockChoices, options.SponsorBlockMode);

            if (options.SelectedQualities is { Length: > 0 } qs)
                foreach (var q in qs) _selectedQualities.Add(q);
            if (options.SelectedAudioTrackIds is { Length: > 0 } auds)
                foreach (var a in auds) _selectedAudioKeys.Add(a);
            if (options.SelectedSubtitleKeys is { Length: > 0 } subs)
                foreach (var s in subs) _selectedSubtitleKeys.Add(s);

            if (_availableTracks is not null)
                SeedInitialTrackSelections(_availableTracks);

            EnforceContainerGuardrails(changedStyled: false);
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

    private void EnforceContainerGuardrails(bool changedStyled)
    {
        var isCustomDest = DestinationRow.Selected == 1;
        var isAudioOnly = MediaModeRow.Selected == 1;
        var isEmbeddedSubs = SubtitleModeRow.Selected == 1;
        if (!isCustomDest || isAudioOnly || !isEmbeddedSubs)
            return;

        var selectedContainer = GetSelectedContainer();
        if (changedStyled)
        {
            // Enabling styled embedded subs forces container to MKV if an incompatible container was chosen
            if (StyledSubtitlesRow.Active &&
                selectedContainer is DownloadContainerFormat.Mp4 or DownloadContainerFormat.Webm)
            {
                SelectContainer(DownloadContainerFormat.Mkv);
            }
        }
        else
        {
            // Picking MP4/WebM while embedded styled subs are on turns Styled off (mutually exclusive)
            if (StyledSubtitlesRow.Active &&
                selectedContainer is DownloadContainerFormat.Mp4 or DownloadContainerFormat.Webm)
            {
                StyledSubtitlesRow.Active = false;
            }
        }
    }

    private void SelectContainer(DownloadContainerFormat target)
    {
        for (var i = 0; i < _activeContainers.Count; i++)
        {
            if (_activeContainers[i] == target)
            {
                ContainerRow.Selected = (uint)i;
                break;
            }
        }
    }

    private void UpdateDynamicVisibility()
    {
        if (request.IsManageOffline)
            return;

        var isCustomDest = DestinationRow.Selected == 1;
        var isAudioOnly = MediaModeRow.Selected == 1;
        var hasDynamicTracks = IsSingleVideoMode && _availableTracks is not null;
        var hasSubtitles = SubtitleModeRow.Selected != 0;

        CustomFolderRow.Visible = isCustomDest;
        SponsorblockGroup.Visible = isCustomDest;

        // Library destination uses managed bundles — hide export-only container/embed rows
        ContainerRow.Visible = isCustomDest;
        EmbedMetadataRow.Visible = isCustomDest;
        EmbedThumbnailRow.Visible = isCustomDest;
        SubtitleModeRow.Visible = isCustomDest || !hasDynamicTracks;

        QualityRow.Visible = !isAudioOnly && (isCustomDest || !hasDynamicTracks);
        CodecRow.Visible = !isAudioOnly;

        StyledSubtitlesRow.Visible = (!isCustomDest && hasDynamicTracks) || hasSubtitles;
        SubtitleLangRow.Visible = hasSubtitles && !hasDynamicTracks;

        if (isCustomDest)
        {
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

        if (hasDynamicTracks)
            RebuildDynamicTrackLists();
        else
        {
            DynamicQualitiesGroup.Visible = false;
            DynamicAudioGroup.Visible = false;
            DynamicSubtitlesGroup.Visible = false;
        }
    }

    private void RebuildDynamicTrackLists()
    {
        if (SingleVideo is not { } video)
            return;

        if (request.IsManageOffline)
        {
            BuildManageOfflineLists(video);
            return;
        }

        if (_availableTracks is null)
            return;

        var isCustomDest = DestinationRow.Selected == 1;
        var isAudioOnly = MediaModeRow.Selected == 1;
        var showSubs = !isCustomDest || SubtitleModeRow.Selected != 0;

        // Qualities (multi-select for Library; Custom Folder uses single QualityRow)
        ClearListBox(DynamicQualitiesList);
        var showDynamicQualities = !isCustomDest && !isAudioOnly && _availableTracks.Qualities.Count > 0;
        DynamicQualitiesGroup.Visible = showDynamicQualities;
        if (showDynamicQualities)
        {
            foreach (var q in _availableTracks.Qualities)
            {
                var row = ActionRow.New();
                row.Title = q;
                var check = CheckButton.New();
                check.Active = _selectedQualities.Contains(q);
                check.Valign = Align.Center;
                var qualityCopy = q;
                check.OnToggled += (sender, _) =>
                {
                    if (sender.Active) _selectedQualities.Add(qualityCopy);
                    else _selectedQualities.Remove(qualityCopy);
                    UpdateConfirmSensitivity();
                };
                row.AddPrefix(check);
                row.ActivatableWidget = check;
                DynamicQualitiesList.Append(row);
            }
        }

        // Audio tracks (show whenever video has multiple audio tracks)
        ClearListBox(DynamicAudioList);
        var showDynamicAudio = _availableTracks.AudioTracks.Count > 1;
        DynamicAudioGroup.Visible = showDynamicAudio;
        if (showDynamicAudio)
        {
            foreach (var audio in _availableTracks.AudioTracks)
            {
                var key = LibraryAudioTrack.BuildCanonicalKey(audio.TrackId, audio.LanguageCode, audio.IsAutoDubbed);
                var row = ActionRow.New();
                row.Title = audio.DisplayName;
                row.Subtitle = audio.IsDefault ? "Default" : audio.IsAutoDubbed ? "Auto-dubbed" : string.Empty;
                var check = CheckButton.New();
                check.Active = _selectedAudioKeys.Contains(key);
                check.Valign = Align.Center;
                check.OnToggled += (sender, _) =>
                {
                    if (sender.Active) _selectedAudioKeys.Add(key);
                    else _selectedAudioKeys.Remove(key);
                };
                row.AddPrefix(check);
                row.ActivatableWidget = check;
                DynamicAudioList.Append(row);
            }
        }

        // Subtitles
        ClearListBox(DynamicSubtitlesList);
        var showDynamicSubs = showSubs && _availableTracks.Subtitles.Count > 0;
        DynamicSubtitlesGroup.Visible = showDynamicSubs;
        if (showDynamicSubs)
        {
            foreach (var sub in _availableTracks.Subtitles)
            {
                var key = LibrarySubtitleTrack.BuildCanonicalKey(sub.LanguageCode, sub.IsAutoGenerated);
                var row = ActionRow.New();
                row.Title = sub.DisplayName;
                row.Subtitle = sub.IsAutoGenerated ? "Auto-generated" : string.Empty;
                var check = CheckButton.New();
                check.Active = _selectedSubtitleKeys.Contains(key);
                check.Valign = Align.Center;
                check.OnToggled += (sender, _) =>
                {
                    if (sender.Active) _selectedSubtitleKeys.Add(key);
                    else _selectedSubtitleKeys.Remove(key);
                };
                row.AddPrefix(check);
                row.ActivatableWidget = check;
                DynamicSubtitlesList.Append(row);
            }
        }
    }

    private void BuildManageOfflineLists(VideoSummary video)
    {
        var entry = libraryService?.TryGetEntry(video.Id);
        var libraryDir = libraryService?.LibraryDirectory ?? string.Empty;
        var isOffline = offlineMode?.IsOfflineMode == true;
        var activeJobs = downloadService?.Jobs
            .Where(j => j.IsTrackAddition && string.Equals(j.Video.Id, video.Id, StringComparison.Ordinal))
            .ToArray() ?? [];

        // 1. Video Qualities
        ClearListBox(DynamicQualitiesList);
        var localVideos = entry?.VideoTracks
            .Where(v => v.IsAvailable(libraryDir))
            .ToDictionary(static v => v.QualityLabel, StringComparer.OrdinalIgnoreCase) ?? [];

        var allQualities = new List<string>();
        var seenQ = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!isOffline && _availableTracks is not null)
        {
            foreach (var q in _availableTracks.Qualities)
                if (seenQ.Add(q)) allQualities.Add(q);
        }

        foreach (var lv in localVideos.Values.OrderByDescending(static v => v.Height))
            if (seenQ.Add(lv.QualityLabel)) allQualities.Add(lv.QualityLabel);

        DynamicQualitiesGroup.Visible = allQualities.Count > 0;
        foreach (var q in allQualities)
        {
            localVideos.TryGetValue(q, out var downloaded);
            var activeJob = FindActiveTrackJob(activeJobs, DownloadTrackKind.Video, q);
            var row = CreateManageTrackRow(
                title: q,
                downloadedSubtitle: downloaded is not null
                    ? DownloadActionHelper.FormatBytes(downloaded.FileSizeBytes)
                    : string.Empty,
                isDownloaded: downloaded is not null,
                activeJob: activeJob,
                canDownload: !isOffline && downloadService is not null,
                onDownload: () => EnqueueSingleTrack(video, new DownloadTrackTarget(
                    DownloadTrackKind.Video, q, q, VideoQualities.ParseTargetHeight(q))),
                onDelete: () => libraryService?.RemoveVideoTrackAsync(video.Id, q).FireAndForget(Logger));
            DynamicQualitiesList.Append(row);
        }

        // 2. Audio Tracks
        ClearListBox(DynamicAudioList);
        var localAudios = entry?.AudioTracks
            .Where(a => a.IsAvailable(libraryDir))
            .ToDictionary(static a => a.CanonicalKey, StringComparer.OrdinalIgnoreCase) ?? [];

        var audioRows = new List<(string Key, string Label, string? Lang, bool IsAutoDub, LibraryAudioTrack? Local)>();
        var seenA = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var la in localAudios.Values)
            if (seenA.Add(la.CanonicalKey))
                audioRows.Add((la.CanonicalKey, la.DisplayName, la.LanguageCode, la.IsAutoDubbed, la));

        if (!isOffline && _availableTracks is not null)
        {
            foreach (var oa in _availableTracks.AudioTracks)
            {
                var key = LibraryAudioTrack.BuildCanonicalKey(oa.TrackId, oa.LanguageCode, oa.IsAutoDubbed);
                if (seenA.Add(key))
                    audioRows.Add((key, oa.DisplayName, oa.LanguageCode, oa.IsAutoDubbed, null));
            }
        }

        DynamicAudioGroup.Visible = audioRows.Count > 0;
        foreach (var a in audioRows)
        {
            var activeJob = FindActiveTrackJob(activeJobs, DownloadTrackKind.Audio, a.Key);
            var subtitle = a.Local is not null
                ? a.IsAutoDub
                    ? $"Auto-dubbed · {DownloadActionHelper.FormatBytes(a.Local.FileSizeBytes)}"
                    : DownloadActionHelper.FormatBytes(a.Local.FileSizeBytes)
                : a.IsAutoDub
                    ? "Auto-dubbed"
                    : string.Empty;
            var row = CreateManageTrackRow(
                title: a.Label,
                downloadedSubtitle: subtitle,
                isDownloaded: a.Local is not null,
                activeJob: activeJob,
                canDownload: !isOffline && downloadService is not null,
                onDownload: () => EnqueueSingleTrack(video, new DownloadTrackTarget(
                    DownloadTrackKind.Audio, a.Key, a.Label, LanguageCode: a.Lang)),
                onDelete: () => libraryService?.RemoveAudioTrackAsync(video.Id, a.Key).FireAndForget(Logger));
            DynamicAudioList.Append(row);
        }

        // 3. Subtitles
        ClearListBox(DynamicSubtitlesList);
        var localSubs = entry?.SubtitleTracks
            .Where(s => s.IsAvailable(libraryDir))
            .ToDictionary(static s => s.CanonicalKey, StringComparer.OrdinalIgnoreCase) ?? [];

        var subRows = new List<(string Key, string Label, string Lang, bool IsAuto, LibrarySubtitleTrack? Local)>();
        var seenS = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ls in localSubs.Values)
            if (seenS.Add(ls.CanonicalKey))
                subRows.Add((ls.CanonicalKey, ls.DisplayName, ls.LanguageCode, ls.IsAutoGenerated, ls));

        if (!isOffline && _availableTracks is not null)
        {
            foreach (var os in _availableTracks.Subtitles)
            {
                var key = LibrarySubtitleTrack.BuildCanonicalKey(os.LanguageCode, os.IsAutoGenerated);
                if (seenS.Add(key))
                    subRows.Add((key, os.DisplayName, os.LanguageCode, os.IsAutoGenerated, null));
            }
        }

        DynamicSubtitlesGroup.Visible = subRows.Count > 0;
        foreach (var s in subRows)
        {
            var activeJob = FindActiveTrackJob(activeJobs, DownloadTrackKind.Subtitle, s.Key);
            var subtitle = s.Local is not null
                ? $"{(s.Local.IsStyledAss ? ".ass" : ".vtt")} · {DownloadActionHelper.FormatBytes(s.Local.FileSizeBytes)}"
                : s.IsAuto
                    ? "Auto-generated"
                    : string.Empty;
            var row = CreateManageTrackRow(
                title: s.Label,
                downloadedSubtitle: subtitle,
                isDownloaded: s.Local is not null,
                activeJob: activeJob,
                canDownload: !isOffline && downloadService is not null,
                onDownload: () => EnqueueSingleTrack(video, new DownloadTrackTarget(
                    DownloadTrackKind.Subtitle, s.Key, s.Label, LanguageCode: s.Lang,
                    IsAutoGenerated: s.IsAuto, StyledSubtitles: !s.IsAuto)),
                onDelete: () => libraryService?.RemoveSubtitleTrackAsync(video.Id, s.Lang, s.IsAuto).FireAndForget(Logger));
            DynamicSubtitlesList.Append(row);
        }
    }

    private ActionRow CreateManageTrackRow(
        string title,
        string downloadedSubtitle,
        bool isDownloaded,
        DownloadJob? activeJob,
        bool canDownload,
        Action onDownload,
        Action onDelete)
    {
        var row = ActionRow.New();
        row.Title = title;

        if (activeJob is { IsActive: true })
        {
            var pct = (int)Math.Round(activeJob.ProgressFraction * 100);
            row.Subtitle = activeJob.ProgressFraction > 0
                ? $"{activeJob.StatusText ?? "Downloading…"} ({pct}%)"
                : activeJob.StatusText ?? "Queued…";

            var spinner = Adw.Spinner.New();
            spinner.WidthRequest = 16;
            spinner.HeightRequest = 16;
            spinner.Valign = Align.Center;
            row.AddSuffix(spinner);

            var cancelBtn = Button.NewFromIconName("process-stop-symbolic");
            cancelBtn.TooltipText = "Cancel download";
            cancelBtn.Valign = Align.Center;
            cancelBtn.AddCssClass("flat");
            cancelBtn.AddCssClass("circular");
            var jobId = activeJob.Id;
            cancelBtn.OnClicked += (_, _) => downloadService?.CancelAsync(jobId).FireAndForget(Logger);
            row.AddSuffix(cancelBtn);
            return row;
        }

        row.Subtitle = downloadedSubtitle;

        if (isDownloaded)
        {
            var deleteBtn = Button.NewFromIconName("user-trash-symbolic");
            deleteBtn.TooltipText = $"Delete {title}";
            deleteBtn.Valign = Align.Center;
            deleteBtn.AddCssClass("flat");
            deleteBtn.AddCssClass("circular");
            deleteBtn.OnClicked += (_, _) => onDelete();
            row.AddSuffix(deleteBtn);
        }
        else if (canDownload)
        {
            var dlBtn = Button.NewFromIconName("folder-download-symbolic");
            dlBtn.TooltipText = $"Download {title}";
            dlBtn.Valign = Align.Center;
            dlBtn.AddCssClass("flat");
            dlBtn.AddCssClass("circular");
            dlBtn.OnClicked += (_, _) => onDownload();
            row.AddSuffix(dlBtn);
        }

        return row;
    }

    private void EnqueueSingleTrack(VideoSummary video, DownloadTrackTarget target)
    {
        if (downloadService is null) return;
        var codec = preferencesService.GetPreferences().PreferredCodec;
        downloadService.EnqueueTrackAsync(new TrackDownloadEnqueueRequest(video, target, codec))
            .FireAndForget(Logger);
    }

    private static DownloadJob? FindActiveTrackJob(DownloadJob[] jobs, DownloadTrackKind kind, string key)
    {
        foreach (var j in jobs)
        {
            if (j.IsActive && j.TrackTarget is { } t && t.Kind == kind &&
                string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase))
                return j;
        }

        return null;
    }

    private static void ClearListBox(ListBox listBox)
    {
        while (listBox.GetFirstChild() is { } child)
            listBox.Remove(child);
    }

    private void UpdateCustomFolderDisplay()
    {
        CustomFolderRow.Subtitle = string.IsNullOrWhiteSpace(_customFolderPath)
            ? "No folder selected"
            : _customFolderPath;
    }

    private void UpdateConfirmSensitivity()
    {
        if (request.IsManageOffline)
            return;

        var destOk = DestinationRow.Selected == 0 || !string.IsNullOrWhiteSpace(_customFolderPath);
        var nameOk = !request.IsPresetEditor || !string.IsNullOrWhiteSpace(((Editable)PresetNameRow).GetText());
        var hasDynamicQualitySelection =
            !(DestinationRow.Selected == 0 && MediaModeRow.Selected == 0 && IsSingleVideoMode &&
              _availableTracks is { Qualities.Count: > 0 } && _selectedQualities.Count == 0);
        ConfirmButton.Sensitive = destOk && nameOk && hasDynamicQualitySelection;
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
        var hasDynamic = IsSingleVideoMode && _availableTracks is not null;

        return new DownloadOptions
        {
            DestinationKind = dest,
            CustomFolderPath = dest == DownloadDestinationKind.CustomFolder ? _customFolderPath : null,
            MediaMode = mode,
            Quality = AtIndex(QualityChoices, QualityRow.Selected, VideoQuality.Best),
            PreferredCodec = AtIndex(CodecChoices, CodecRow.Selected, PreferredVideoCodec.Any),
            Container = GetSelectedContainer(),
            SubtitleMode = dest == DownloadDestinationKind.Library && hasDynamic
                ? (_selectedSubtitleKeys.Count > 0 ? DownloadSubtitleMode.Sidecar : DownloadSubtitleMode.None)
                : AtIndex(SubtitleChoices, SubtitleModeRow.Selected, DownloadSubtitleMode.None),
            SubtitleLanguage = ((Editable)SubtitleLangRow).GetText(),
            StyledSubtitles = StyledSubtitlesRow.Active,
            EmbedMetadata = EmbedMetadataRow.Active,
            EmbedThumbnail = EmbedThumbnailRow.Active,
            SponsorBlockMode = AtIndex(SponsorBlockChoices, SponsorblockRow.Selected,
                SponsorBlockDownloadMode.MarkAsChapters),
            SelectedQualities = hasDynamic && dest == DownloadDestinationKind.Library && mode == DownloadMediaMode.VideoAndAudio
                ? [.. _selectedQualities]
                : null,
            SelectedAudioTrackIds = hasDynamic && _selectedAudioKeys.Count > 0
                ? [.. _selectedAudioKeys]
                : null,
            SelectedSubtitleKeys = hasDynamic && _selectedSubtitleKeys.Count > 0
                ? [.. _selectedSubtitleKeys]
                : null
        }.Normalized();
    }

    private static uint IndexOf<T>(T[] choices, T value) =>
        (uint)Math.Max(0, Array.IndexOf(choices, value));

    private static T AtIndex<T>(T[] choices, uint index, T fallback) =>
        index < choices.Length ? choices[(int)index] : fallback;

    private void OnPresetNameChanged()
    {
        if (!_loading) UpdateConfirmSensitivity();
    }

    private void OnDestinationChanged()
    {
        if (_loading) return;
        _loading = true;
        try { EnforceContainerGuardrails(changedStyled: false); }
        finally { _loading = false; }
        UpdateDynamicVisibility();
        UpdateConfirmSensitivity();
    }

    private void OnMediaModeChanged()
    {
        if (_loading) return;
        var mode = MediaModeRow.Selected == 1
            ? DownloadMediaMode.AudioOnly
            : DownloadMediaMode.VideoAndAudio;
        _loading = true;
        try
        {
            RefreshContainerChoices(mode, DownloadContainerFormat.Auto);
            EnforceContainerGuardrails(changedStyled: false);
        }
        finally
        {
            _loading = false;
        }

        UpdateDynamicVisibility();
        UpdateConfirmSensitivity();
    }

    private void OnContainerChanged()
    {
        if (_loading) return;
        _loading = true;
        try { EnforceContainerGuardrails(changedStyled: false); }
        finally { _loading = false; }
        UpdateDynamicVisibility();
    }

    private void OnSubtitleModeChanged()
    {
        if (_loading) return;
        _loading = true;
        try { EnforceContainerGuardrails(changedStyled: true); }
        finally { _loading = false; }
        UpdateDynamicVisibility();
    }

    private void OnStyledSubtitlesChanged()
    {
        if (_loading) return;
        _loading = true;
        try { EnforceContainerGuardrails(changedStyled: true); }
        finally { _loading = false; }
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

            var presetId = string.IsNullOrWhiteSpace(request.EditingPreset?.Id)
                ? Guid.NewGuid().ToString("N")
                : request.EditingPreset.Id;
            ticket.Complete(new DownloadOptionsResult(options, new DownloadPreset(presetId, name, options)));
            return;
        }

        ticket.Complete(new DownloadOptionsResult(options));
    }
}
