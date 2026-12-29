using Adw;
using Giral;
using Giral.Adwaita;
using Serilog;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Preferences;

[View]
public sealed partial class PlaybackPreferencesPage(PreferencesViewModel viewModel)
    : View<PreferencesPage, PreferencesViewModel>(viewModel)
{
    private static readonly ILogger Logger = Log.ForContext<PlaybackPreferencesPage>();

    private ScopedCoalescer<string>? _audioLanguageCommit;
    private ScopedCoalescer<string>? _mpvPathCommit;
    private ScopedOperation<string, ExecutablePathStatus>? _pathValidation;
    private ScopedCoalescer<string>? _subtitleLanguageCommit;

    protected override void OnViewModelBound()
    {
        _mpvPathCommit = ViewAsync.Debounce<string>(
            TimeSpan.FromMilliseconds(350),
            _ => ViewModel.CommitMpvExecutablePath());

        _audioLanguageCommit = ViewAsync.Debounce<string>(
            TimeSpan.FromMilliseconds(350),
            _ => ViewModel.CommitPreferredAudioLanguage());

        _subtitleLanguageCommit = ViewAsync.Debounce<string>(
            TimeSpan.FromMilliseconds(350),
            _ => ViewModel.CommitPreferredSubtitleLanguage());

        _pathValidation = ViewAsync.LatestWins<string, ExecutablePathStatus>(
            static (mpvPath, ct) => Task.Run(() => PreferencesViewModel.ValidateExecutablePath(mpvPath), ct),
            ApplyPathStatus,
            debounce: TimeSpan.FromMilliseconds(150));

        Bind(PlaybackBackendRow.AsEnum<PlaybackBackendKind>(static b => b.ToDisplayName()))
            .From(vm => vm.PlaybackBackend)
            .TwoWay();

        Bind(FullscreenRow, r => r.Active)
            .From(vm => vm.OpenInFullscreen)
            .TwoWay();

        Bind(AutoAdvanceRow, r => r.Active)
            .From(vm => vm.AutoAdvanceNextVideo)
            .TwoWay();

        Bind(ResumeModeRow.AsEnum<ResumePlaybackMode>(FormatResumeMode))
            .From(vm => vm.ResumeMode)
            .TwoWay();

        Bind(ExternalMpvGroup, g => g.Visible)
            .From(vm => vm.IsExternalMpvSelected);

        Bind(MpvPathRow, r => r.Text_)
            .From(vm => vm.MpvExecutablePath)
            .TwoWay();

        Observe(ViewModel, vm => vm.MpvExecutablePath, value =>
        {
            _pathValidation?.Trigger(value);
            _mpvPathCommit?.Publish(value);
        }, false);

        Observe(ViewModel, vm => vm.IsExternalMpvSelected, isExternal =>
        {
            if (isExternal)
                _pathValidation?.Trigger(ViewModel.MpvExecutablePath);
        });

        Bind(QualityRow.AsEnum<VideoQuality>(static q => q.ToPersistedString()))
            .From(vm => vm.VideoQuality)
            .TwoWay();

        Bind(PreferredCodecRow.AsEnum<PreferredVideoCodec>(static c => c.ToDisplayString()))
            .From(vm => vm.PreferredCodec)
            .TwoWay();

        Bind(AudioLanguageRow, r => r.Text_)
            .From(vm => vm.PreferredAudioLanguage)
            .TwoWay();

        Observe(ViewModel, vm => vm.PreferredAudioLanguage,
            value => _audioLanguageCommit?.Publish(value),
            false);

        Bind(SubtitleLanguageRow, r => r.Text_)
            .From(vm => vm.PreferredSubtitleLanguage)
            .TwoWay();

        Observe(ViewModel, vm => vm.PreferredSubtitleLanguage,
            value => _subtitleLanguageCommit?.Publish(value),
            false);

        Bind(FastStartupRow, r => r.Active)
            .From(vm => vm.ExperimentalFastStartupEnabled)
            .TwoWay();
    }

    private void ApplyPathStatus(ExecutablePathStatus status)
    {
        if (IsRetired)
            return;

        MpvStatusRow.SetSubtitle(status.Detail);
        MpvStatusLabel.SetLabel(status.Found ? "Found" : "Not found");
        MpvStatusLabel.RemoveCssClass("success");
        MpvStatusLabel.RemoveCssClass("error");
        MpvStatusLabel.AddCssClass(status.Found ? "success" : "error");
    }

    private async Task OnBrowseMpvClicked(CancellationToken ct)
    {
        try
        {
            var file = await Files.OpenAsync(new FileOpenOptions
            {
                Title = "Choose mpv executable",
                AcceptLabel = "Open"
            }, ct);
            var path = file?.GetPath();
            if (string.IsNullOrWhiteSpace(path) || IsRetired)
                return;

            ViewModel.MpvExecutablePath = path;
            ViewModel.CommitMpvExecutablePath();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to choose mpv executable");
        }
    }

    private static string FormatResumeMode(ResumePlaybackMode mode)
    {
        return mode switch
        {
            ResumePlaybackMode.Ask => "Ask before resuming",
            ResumePlaybackMode.Automatic => "Resume automatically",
            _ => "Off"
        };
    }
}