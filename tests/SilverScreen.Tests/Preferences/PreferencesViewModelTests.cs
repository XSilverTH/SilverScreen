using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Preferences;

namespace SilverScreen.Tests.Preferences;

public sealed class PreferencesViewModelTests
{
    [Fact]
    public void ResumeMode_Automatic_SetsAutomaticAndClearsOnDemand()
    {
        var service = new FakePreferencesService(new AppPreferences
        {
            ResumePlaybackOnDemand = true
        });
        using var viewModel = new PreferencesViewModel(service);
        Assert.Equal(ResumePlaybackMode.Ask, viewModel.ResumeMode);

        viewModel.ResumeMode = ResumePlaybackMode.Automatic;

        Assert.Equal(ResumePlaybackMode.Automatic, viewModel.ResumeMode);
        Assert.True(service.Saved!.ResumePlaybackAutomatically);
        Assert.False(service.Saved.ResumePlaybackOnDemand);
    }

    [Fact]
    public void ResumeMode_Ask_SetsOnDemandAndClearsAutomatic()
    {
        var service = new FakePreferencesService(new AppPreferences
        {
            ResumePlaybackAutomatically = true
        });
        using var viewModel = new PreferencesViewModel(service);
        Assert.Equal(ResumePlaybackMode.Automatic, viewModel.ResumeMode);

        viewModel.ResumeMode = ResumePlaybackMode.Ask;

        Assert.Equal(ResumePlaybackMode.Ask, viewModel.ResumeMode);
        Assert.True(service.Saved!.ResumePlaybackOnDemand);
        Assert.False(service.Saved.ResumePlaybackAutomatically);
    }

    [Fact]
    public void ResumeMode_Off_ClearsBothFlags()
    {
        var service = new FakePreferencesService(new AppPreferences
        {
            ResumePlaybackAutomatically = true,
            ResumePlaybackOnDemand = true
        });
        using var viewModel = new PreferencesViewModel(service);
        Assert.Equal(ResumePlaybackMode.Automatic, viewModel.ResumeMode);

        viewModel.ResumeMode = ResumePlaybackMode.Off;

        Assert.Equal(ResumePlaybackMode.Off, viewModel.ResumeMode);
        Assert.False(service.Saved!.ResumePlaybackAutomatically);
        Assert.False(service.Saved.ResumePlaybackOnDemand);
    }

    [Fact]
    public void PersistenceFailure_RevertsPropertyAndRaisesPersistenceError()
    {
        var original = new AppPreferences { ThemeMode = ThemeMode.Light };
        var service = new FakePreferencesService(original) { ThrowOnSave = true };
        using var viewModel = new PreferencesViewModel(service);

        string? errorMessage = null;
        viewModel.PersistenceError += (_, message) => errorMessage = message;

        viewModel.Theme = ThemeMode.Dark;

        Assert.Equal(ThemeMode.Light, viewModel.Theme);
        Assert.Equal(PreferencesViewModel.PersistenceErrorMessage, errorMessage);
        Assert.Null(service.Saved);
    }

    [Fact]
    public void VideoQualityAndPreferredCodec_PersistCorrectly()
    {
        var service = new FakePreferencesService(new AppPreferences());
        using var viewModel = new PreferencesViewModel(service);

        viewModel.VideoQuality = VideoQuality.P2160;
        viewModel.PreferredCodec = PreferredVideoCodec.Av1;

        Assert.Equal(VideoQuality.P2160, service.Saved!.Quality);
        Assert.Equal(PreferredVideoCodec.Av1, service.Saved.PreferredCodec);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExperimentalFastStartupEnabled_MapsInverselyToDisablePreference(bool initiallyDisabled)
    {
        var service = new FakePreferencesService(new AppPreferences
        {
            DisableExperimentalFastStartup = initiallyDisabled
        });
        using var viewModel = new PreferencesViewModel(service);
        Assert.Equal(!initiallyDisabled, viewModel.ExperimentalFastStartupEnabled);

        viewModel.ExperimentalFastStartupEnabled = initiallyDisabled;

        Assert.Equal(!initiallyDisabled, service.GetPreferences().DisableExperimentalFastStartup);
    }

    [Fact]
    public void UpdatingPreference_LeavesCaptionToggleChangedExternallyIntact()
    {
        var service = new FakePreferencesService(new AppPreferences { PreferredSubtitleLanguage = "en" });
        using var viewModel = new PreferencesViewModel(service);
        service.SavePreferences(service.GetPreferences() with { SubtitlesEnabled = false });

        viewModel.VideoQuality = VideoQuality.P1080;

        Assert.Equal(VideoQuality.P1080, service.Saved!.Quality);
        Assert.False(service.Saved.SubtitlesEnabled);
    }

    [Fact]
    public void MpvExecutablePath_AllowsEmptyDraftWhileTyping_AndRestoresDefaultOnFinalCommit()
    {
        var service = new FakePreferencesService(new AppPreferences { MpvExecutablePath = "/usr/bin/mpv" });
        using var viewModel = new PreferencesViewModel(service);

        viewModel.MpvExecutablePath = "";
        viewModel.CommitMpvExecutablePath();

        // While editing, empty text is preserved in the draft and not immediately overwritten on disk
        Assert.Equal("", viewModel.MpvExecutablePath);
        Assert.Null(service.Saved);

        // On final commit (e.g. closing preferences), empty normalizes back to default "mpv"
        viewModel.CommitMpvExecutablePath(true);

        Assert.Equal(AppPreferences.DefaultMpvExecutablePath, viewModel.MpvExecutablePath);
        Assert.Equal(AppPreferences.DefaultMpvExecutablePath, service.Saved!.MpvExecutablePath);
    }

    [Fact]
    public void SponsorBlockSummary_ReflectsBehaviorAndCategoryCount()
    {
        var service = new FakePreferencesService(new AppPreferences
        {
            SponsorBlockAutoSkipEnabled = false,
            SponsorBlockSegmentDisplayEnabled = false,
            SponsorBlockCategories = [SponsorBlockCategories.Sponsor]
        });
        using var viewModel = new PreferencesViewModel(service);

        Assert.False(viewModel.IsSponsorBlockActive);
        Assert.Equal("Off", viewModel.SponsorBlockSummary);

        viewModel.SponsorBlockSegmentDisplayEnabled = true;
        Assert.True(viewModel.IsSponsorBlockActive);
        Assert.Equal("Timeline markers only · 1 category", viewModel.SponsorBlockSummary);

        viewModel.SponsorBlockAutoSkipEnabled = true;
        viewModel.SetSponsorBlockCategory(SponsorBlockCategories.Intro, true);
        Assert.Equal("Auto-skip and timeline markers · 2 categories", viewModel.SponsorBlockSummary);
    }

    [Fact]
    public void DownloadPresets_SaveAndDelete_PersistCorrectly()
    {
        var service = new FakePreferencesService(new AppPreferences());
        using var viewModel = new PreferencesViewModel(service);
        var preset = new DownloadPreset("p1", "Audio MP3",
            new DownloadOptions { MediaMode = DownloadMediaMode.AudioOnly });

        viewModel.SaveDownloadPreset(preset);
        Assert.Single(viewModel.DownloadPresets);
        Assert.Equal("Audio MP3", service.Saved!.DownloadPresets[0].Name);

        viewModel.DeleteDownloadPreset("p1");
        Assert.Empty(viewModel.DownloadPresets);
        Assert.Empty(service.Saved.DownloadPresets);
    }

    private sealed class FakePreferencesService(AppPreferences initial) : IPreferencesService
    {
        private AppPreferences _current = initial;

        public bool ThrowOnSave { get; init; }
        public AppPreferences? Saved { get; private set; }
        public event EventHandler<AppPreferences>? PreferencesChanged;

        public AppPreferences GetPreferences()
        {
            return _current;
        }

        public void SavePreferences(AppPreferences preferences)
        {
            if (ThrowOnSave) throw new PreferencesPersistenceException("test", new IOException());

            Saved = preferences;
            _current = preferences;
            PreferencesChanged?.Invoke(this, preferences);
        }
    }
}