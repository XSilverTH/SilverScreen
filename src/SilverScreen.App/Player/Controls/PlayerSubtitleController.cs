using Gtk;
using Serilog;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;
using XSTH.Blueprint.Helpers;

namespace SilverScreen.Player.Controls;

internal sealed class PlayerSubtitleController(
    IPreferencesService preferences,
    DropDown dropdown,
    StringList model,
    Button button,
    Action<long> selectTrack)
    : IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<PlayerSubtitleController>();
    private readonly DisposeScope _lifetime = new();
    private bool _buttonInitialized;
    private bool _lastButtonSensitive;
    private string? _lastButtonTooltip;
    private string? _lastPreferredLanguage;
    private bool _suppressSelectionChanged;
    private IReadOnlyList<LibMpvSubtitleTrack> _tracks = [];

    public void Dispose()
    {
        if (_lifetime.IsDisposed) return;
        _lifetime.Dispose();
    }

    public void UpdateTracks(IReadOnlyList<LibMpvSubtitleTrack> tracks, bool suppressSelectionChanged)
    {
        if (_lifetime.IsDisposed) return;
        if (AreTracksEqual(_tracks, tracks))
        {
            UpdateButtonIfPreferenceChanged();
            return;
        }

        var trackItemsChanged = !HaveSameTrackLabels(_tracks, tracks);
        _tracks = tracks;

        uint selected = 0;
        for (var index = 0; index < tracks.Count; index++)
        {
            if (!tracks[index].IsSelected) continue;
            selected = (uint)index + 1;
            break;
        }

        // Replacing the model can itself emit notify::selected before SetSelected.
        _suppressSelectionChanged = suppressSelectionChanged;
        try
        {
            if (trackItemsChanged)
            {
                var labels = new string[tracks.Count + 1];
                labels[0] = "Off";
                for (var index = 0; index < tracks.Count; index++)
                    labels[index + 1] = tracks[index].Label;
                model.Splice(0, model.GetNItems(), labels);
            }

            if (dropdown.GetSelected() != selected) dropdown.SetSelected(selected);
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        UpdateButton();
    }

    private static bool AreTracksEqual(IReadOnlyList<LibMpvSubtitleTrack> a, IReadOnlyList<LibMpvSubtitleTrack> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i])
                return false;
        return true;
    }

    private static bool HaveSameTrackLabels(IReadOnlyList<LibMpvSubtitleTrack> a, IReadOnlyList<LibMpvSubtitleTrack> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i].Id != b[i].Id || !string.Equals(a[i].Label, b[i].Label, StringComparison.Ordinal))
                return false;
        return true;
    }

    public void OnSelectionChanged()
    {
        if (_lifetime.IsDisposed || _suppressSelectionChanged || _tracks.Count == 0) return;

        var selected = dropdown.GetSelected();
        if (selected is 0 or > int.MaxValue || selected > _tracks.Count)
        {
            selectTrack(0);
            return;
        }

        var track = _tracks[(int)selected - 1];
        selectTrack(track.Id);
        SavePreferredSubtitle(track.Language);
    }

    public string ShowPreferredSubtitle()
    {
        if (_lifetime.IsDisposed) return "Off";

        var preferredLanguage = preferences.GetPreferences().PreferredSubtitleLanguage;
        var track = _tracks.FirstOrDefault(track =>
            SubtitleLanguageMatches(track.Language, preferredLanguage));
        if (track is null) return "Off";
        if (track.IsSelected)
        {
            selectTrack(0);
            return "Off";
        }

        selectTrack(track.Id);
        return !string.IsNullOrWhiteSpace(track.Label) ? track.Label :
            !string.IsNullOrWhiteSpace(track.Language) ? track.Language : "On";
    }

    private static bool SubtitleLanguageMatches(string language, string preferredLanguage)
    {
        if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(preferredLanguage)) return false;
        if (string.Equals(language, preferredLanguage, StringComparison.OrdinalIgnoreCase)) return true;

        var languageSeparator = language.IndexOf('-');
        var preferredLanguageSeparator = preferredLanguage.IndexOf('-');
        return language.AsSpan(0, languageSeparator < 0 ? language.Length : languageSeparator)
            .Equals(preferredLanguage.AsSpan(0,
                    preferredLanguageSeparator < 0 ? preferredLanguage.Length : preferredLanguageSeparator),
                StringComparison.OrdinalIgnoreCase);
    }

    private void SavePreferredSubtitle(string language)
    {
        if (string.IsNullOrWhiteSpace(language)) return;
        var preferences1 = preferences.GetPreferences();
        if (string.Equals(preferences1.PreferredSubtitleLanguage, language, StringComparison.OrdinalIgnoreCase))
        {
            UpdateButton();
            return;
        }

        var updated = preferences1 with { PreferredSubtitleLanguage = language };
        try
        {
            preferences.SavePreferences(updated);
            UpdateButton();
        }
        catch (PreferencesPersistenceException exception)
        {
            Logger.Warning(exception, "Could not save preferred subtitle language");
        }
    }

    private void UpdateButtonIfPreferenceChanged()
    {
        var preferredLanguage = preferences.GetPreferences().PreferredSubtitleLanguage;
        if (_buttonInitialized &&
            string.Equals(_lastPreferredLanguage, preferredLanguage, StringComparison.OrdinalIgnoreCase))
            return;

        UpdateButton(preferredLanguage);
    }

    private void UpdateButton()
    {
        UpdateButton(preferences.GetPreferences().PreferredSubtitleLanguage);
    }

    private void UpdateButton(string preferredLanguage)
    {
        _lastPreferredLanguage = preferredLanguage;
        LibMpvSubtitleTrack? track = null;
        for (var i = 0; i < _tracks.Count; i++)
        {
            if (!SubtitleLanguageMatches(_tracks[i].Language, preferredLanguage)) continue;
            track = _tracks[i];
            break;
        }

        var sensitive = track is not null;
        var tooltip = track is null
            ? "Choose a subtitle in player settings to set your preference"
            : track.IsSelected
                ? "Turn off preferred subtitles (C)"
                : $"Use preferred subtitles: {preferredLanguage} (C)";

        if (!_buttonInitialized || _lastButtonSensitive != sensitive)
        {
            _lastButtonSensitive = sensitive;
            button.SetSensitive(sensitive);
        }

        if (!_buttonInitialized || !string.Equals(_lastButtonTooltip, tooltip, StringComparison.Ordinal))
        {
            _lastButtonTooltip = tooltip;
            button.SetTooltipText(tooltip);
        }

        _buttonInitialized = true;
    }
}