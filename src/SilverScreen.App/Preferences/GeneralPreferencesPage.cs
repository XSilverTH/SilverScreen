using Adw;
using Giral;
using Giral.Adwaita;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Preferences;

[View]
public sealed partial class GeneralPreferencesPage(PreferencesViewModel viewModel)
    : View<PreferencesPage, PreferencesViewModel>(viewModel)
{
    private ScopedCoalescer<string>? _languageCommit;

    public event Action? SponsorBlockRequested;

    protected override void OnViewModelBound()
    {
        _languageCommit = ViewAsync.Debounce<string>(
            TimeSpan.FromMilliseconds(350),
            _ => ViewModel.CommitYouTubeLanguage());

        Bind(ThemeRow.AsEnum<ThemeMode>(FormatTheme))
            .From(vm => vm.Theme)
            .TwoWay();

        Bind(YoutubeLanguageRow, r => r.Text_)
            .From(vm => vm.YouTubeLanguage)
            .TwoWay();

        Observe(ViewModel, vm => vm.YouTubeLanguage,
            value => _languageCommit?.Publish(value),
            false);

        Bind(YoutubePlaybackTelemetryRow, r => r.Active)
            .From(vm => vm.YouTubePlaybackTelemetryEnabled)
            .TwoWay();

        Bind(DiscordRichPresenceRow, r => r.Active)
            .From(vm => vm.DiscordRichPresenceEnabled)
            .TwoWay();

        Bind(RydEnabledRow, r => r.Active)
            .From(vm => vm.RydEnabled)
            .TwoWay();

        Bind(SponsorblockRow, r => r.Subtitle)
            .From(vm => vm.SponsorBlockSummary);
    }

    private void OnSponsorBlockActivated()
    {
        SponsorBlockRequested?.Invoke();
    }

    private static string FormatTheme(ThemeMode theme)
    {
        return theme switch
        {
            ThemeMode.Light => "Light",
            ThemeMode.Dark => "Dark",
            _ => "Follow System"
        };
    }
}