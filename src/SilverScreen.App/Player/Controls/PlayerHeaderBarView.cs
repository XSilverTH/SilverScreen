using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Downloads;
using HeaderBar = Adw.HeaderBar;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Player overlay header bar reactively bound to <see cref="PlayerViewModel" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerHeaderBarView(
    PlayerViewModel viewModel,
    IPreferencesService preferences,
    IDownloadService? downloads = null,
    INotificationService? notifications = null)
    : View<HeaderBar>
{
    private static readonly ILogger Logger = Log.ForContext<PlayerHeaderBarView>();
    private DownloadActionHelper.PresetPopoverHandle? _downloadPopover;

    public bool IsPopoverOpen => _downloadPopover is not null;

    protected override void OnInitialized()
    {
        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.CurrentVideo, _ => UpdateDownloadButtonState());
        bindings.Observe(static vm => vm.IsCurrentVideoInLibrary, _ => UpdateDownloadButtonState());
        bindings.Observe(static vm => vm.IsOfflineMode, _ => UpdateDownloadButtonState());
        bindings.Observe(static vm => vm.IsFullscreen, ApplyFullscreen);

        var rightClick = GestureClick.New();
        rightClick.Button = 3;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onRightClick = OnDownloadButtonRightClicked;
        rightClick.OnPressed += onRightClick;
        PlayerDownloadButton.AddController(rightClick);

        Lifetime.OnRetire(() =>
        {
            rightClick.OnPressed -= onRightClick;
            PlayerDownloadButton.RemoveController(rightClick);
            _downloadPopover?.Dispose();
            _downloadPopover = null;
        });

        UpdateDownloadButtonState();
    }

    private void ApplyFullscreen(bool isFullscreen)
    {
        PlayerFullscreenButton.SetIconName(isFullscreen ? "view-restore-symbolic" : "view-fullscreen-symbolic");
        PlayerFullscreenButton.SetTooltipText(isFullscreen ? "Exit fullscreen" : "Toggle fullscreen");
    }

    private void UpdateDownloadButtonState()
    {
        var video = viewModel.CurrentVideo;
        var isValidVideo = downloads is not null &&
                           video is { Id: { } id } &&
                           PlaybackRequest.LooksLikeYouTubeVideoId(id);

        if (!isValidVideo)
        {
            PlayerDownloadButton.Visible = false;
            return;
        }

        var inLibrary = viewModel.IsCurrentVideoInLibrary;
        if (viewModel.IsOfflineMode && !inLibrary)
        {
            PlayerDownloadButton.Visible = false;
            return;
        }

        PlayerDownloadButton.Visible = true;
        PlayerDownloadButton.SetCssClass("accent", inLibrary);
        PlayerDownloadButton.SetIconName("folder-download-symbolic");
        PlayerDownloadButton.SetTooltipText(inLibrary ? "Manage offline" : "Download");
    }

    private void OnBackButtonClicked()
    {
        viewModel.ReturnToShell();
    }

    private void OnDownloadButtonClicked()
    {
        if (downloads is null || viewModel.CurrentVideo is not { } video)
            return;

        if (viewModel.IsCurrentVideoInLibrary)
        {
            DownloadActionHelper.PresentManageOfflineDialog(
                PlayerDownloadButton,
                Context,
                video,
                viewModel.CurrentAvailableOnlineTracks);
            return;
        }

        if (viewModel.IsOfflineMode)
            return;

        // 1-click download of exact current playing settings to Library
        var options = BuildCurrentPlaybackDownloadOptions();
        DownloadActionHelper.EnqueueAsync([video], options, null, downloads, notifications)
            .FireAndForget(Logger);
    }

    private void OnDownloadButtonRightClicked(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        if (downloads is null || viewModel.CurrentVideo is not { } video || viewModel.IsOfflineMode)
            return;

        sender.SetState(EventSequenceState.Claimed);
        var prefs = preferences.GetPreferences();
        if (DownloadActionHelper.GetBehavior(prefs) == DownloadTriggerBehavior.OpenDialog)
        {
            DownloadActionHelper.PresentOptionsDialog(
                PlayerDownloadButton,
                Context,
                [video],
                downloads,
                notifications,
                initialAvailableTracks: viewModel.CurrentAvailableOnlineTracks);
            return;
        }

        DownloadActionHelper.HandleButtonTrigger(
            PlayerDownloadButton,
            Context,
            () => viewModel.CurrentVideo is { } v ? [v] : [],
            preferences,
            downloads,
            notifications,
            ref _downloadPopover);
    }

    private DownloadOptions BuildCurrentPlaybackDownloadOptions()
    {
        var prefs = preferences.GetPreferences();
        var activeQuality = viewModel.ActiveQuality;
        var isAudioOnly = string.Equals(activeQuality, "Audio", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(activeQuality, "Audio only", StringComparison.OrdinalIgnoreCase);

        string[]? selectedQualities = null;
        if (!isAudioOnly &&
            !string.IsNullOrWhiteSpace(activeQuality) &&
            !string.Equals(activeQuality, "Best", StringComparison.OrdinalIgnoreCase))
        {
            selectedQualities = [activeQuality];
        }

        var selectedAudio = viewModel.AudioTracks.FirstOrDefault(static t => t.IsSelected);
        string[]? selectedAudioIds = selectedAudio is not null
            ? [LibraryAudioTrack.BuildCanonicalKey(selectedAudio.TrackId, selectedAudio.Language, selectedAudio.IsAutoDubbed)]
            : null;

        var selectedSub = viewModel.SubtitleTracks.FirstOrDefault(static t => t.IsSelected);
        string[]? selectedSubKeys = selectedSub is not null && !string.IsNullOrWhiteSpace(selectedSub.Language)
            ? [LibrarySubtitleTrack.BuildCanonicalKey(selectedSub.Language, selectedSub.IsAutoGenerated)]
            : null;

        return new DownloadOptions
        {
            DestinationKind = DownloadDestinationKind.Library,
            MediaMode = isAudioOnly ? DownloadMediaMode.AudioOnly : DownloadMediaMode.VideoAndAudio,
            Quality = VideoQualities.Parse(activeQuality),
            PreferredCodec = prefs.PreferredCodec,
            SubtitleMode = selectedSubKeys is not null ? DownloadSubtitleMode.Sidecar : DownloadSubtitleMode.None,
            StyledSubtitles = true,
            SelectedQualities = selectedQualities,
            SelectedAudioTrackIds = selectedAudioIds,
            SelectedSubtitleKeys = selectedSubKeys
        }.Normalized();
    }
}
