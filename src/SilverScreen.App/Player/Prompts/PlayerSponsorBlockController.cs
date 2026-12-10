using Cairo;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using Object = GObject.Object;

namespace SilverScreen.Player.Prompts;

internal sealed class PlayerSponsorBlockController
{
    private static readonly TimeSpan SkipPromptDuration =
        TimeSpan.FromMilliseconds(PlayerSponsorBlockState.DefaultSkipPromptDurationMilliseconds);

    private readonly AsyncScope _async;

    private readonly LifetimeScope _lifetime;
    private readonly IPreferencesService _preferences;
    private readonly PlaybackSession _session;
    private readonly Button _skipButton;
    private readonly Label _skipLabel;
    private readonly Revealer _skipRevealer;
    private readonly Scale _timeline;
    private readonly DrawingArea _timelineDrawingArea;
    private readonly Overlay _timelineOverlay;
    private ScopedDelay? _promptHideDelay;
    private string? _skipButtonColorClass;

    public PlayerSponsorBlockController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        PlaybackSession session,
        IPreferencesService preferences,
        Scale timeline,
        Overlay timelineOverlay,
        Revealer skipRevealer,
        Button skipButton,
        Label skipLabel)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _timeline = timeline;
        _timelineOverlay = timelineOverlay;
        _skipRevealer = skipRevealer;
        _skipButton = skipButton;
        _skipLabel = skipLabel;

        _skipRevealer.SetVisible(false);
        _skipRevealer.RevealChild = false;

        SignalHandler<Object, Object.NotifySignalArgs> onNotify = OnSkipRevealerNotify;
        Object.NotifySignal.Connect(_skipRevealer, onNotify, detail: "child-revealed");

        _timelineDrawingArea = DrawingArea.New();
        _timelineDrawingArea.SetCanTarget(false);
        _timelineDrawingArea.Halign = Align.Fill;
        _timelineDrawingArea.Valign = Align.Fill;
        _timelineDrawingArea.SetDrawFunc(DrawTimeline);
        _timelineOverlay.AddOverlay(_timelineDrawingArea);

        _session.SponsorBlockSegmentsChanged += OnSegmentsChanged;
        _session.SponsorBlockPromptChanged += OnPromptChanged;
        _session.SessionEnded += OnSessionEnded;
        _session.Failed += OnSessionFailed;

        _lifetime.OnRetire(() =>
        {
            Object.NotifySignal.Disconnect(_skipRevealer, onNotify);
            _session.SponsorBlockSegmentsChanged -= OnSegmentsChanged;
            _session.SponsorBlockPromptChanged -= OnPromptChanged;
            _session.SessionEnded -= OnSessionEnded;
            _session.Failed -= OnSessionFailed;
            HideManualPrompt();
            _timelineOverlay.RemoveOverlay(_timelineDrawingArea);
        });
    }

    private void OnSegmentsChanged(IReadOnlyList<SponsorBlockSegment> segments)
    {
        _async.Post(() => _timelineDrawingArea.QueueDraw());
    }

    private void OnPromptChanged(SponsorBlockSegment? segment)
    {
        _async.Post(() =>
        {
            if (segment is not null)
                ShowManualPrompt(segment);
            else
                HideManualPrompt();
        });
    }

    private void OnSessionEnded()
    {
        _async.Post(() =>
        {
            HideManualPrompt();
            _timelineDrawingArea.QueueDraw();
        });
    }

    private void OnSessionFailed(string detail)
    {
        _async.Post(() =>
        {
            HideManualPrompt();
            _timelineDrawingArea.QueueDraw();
        });
    }

    private void DrawTimeline(DrawingArea drawingArea, Context context, int width, int height)
    {
        var segments = _session.SponsorBlockSegments;
        if (segments.Count == 0 || width <= 0 || height <= 0)
            return;

        var preferences = _preferences.GetPreferences();
        if (!preferences.SponsorBlockSegmentDisplayEnabled)
            return;

        var duration = _session.LastPlaybackState?.Duration > TimeSpan.Zero
            ? _session.LastPlaybackState.Duration
            : _session.CurrentVideo?.Duration ?? TimeSpan.Zero;

        if (duration <= TimeSpan.Zero) return;

        var position = _session.LastPlaybackState?.Position ?? TimeSpan.Zero;
        var (trackStart, trackWidth) = PlayerTimelineGeometry.GetTrack(_timeline, drawingArea, position, duration);
        if (trackWidth <= 0) return;

        const double rangeHeight = 10;
        var rangeY = Math.Max(0, (height - rangeHeight) / 2);

        foreach (var segment in segments)
        {
            if (segment.Start >= duration) continue;
            var start = PlayerTimelineGeometry.GetTrackPosition(segment.Start, duration, trackStart, trackWidth);
            var end = PlayerTimelineGeometry.GetTrackPosition(segment.End, duration, trackStart, trackWidth);
            var color = SponsorBlockCategories.GetColor(segment.Category);
            context.SetSourceRgba(color.Red / 255.0, color.Green / 255.0, color.Blue / 255.0, color.Opacity);
            context.Rectangle(start, rangeY, Math.Max(2, end - start), rangeHeight);
            context.Fill();
        }
    }

    private void OnSkipRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (_skipRevealer is { ChildRevealed: false, RevealChild: false })
            _skipRevealer.SetVisible(false);
    }

    private void ShowManualPrompt(SponsorBlockSegment segment)
    {
        var category = PlayerSponsorBlockState.GetSponsorBlockCategoryLabel(segment.Category);
        _skipLabel.SetText($"Skip {category}");
        _skipButton.SetTooltipText($"Skip {category} (Enter)");
        SetSkipButtonColor(segment.Category);
        _skipRevealer.SetVisible(true);
        _skipRevealer.RevealChild = true;
        ClearPromptTimeout();
        _promptHideDelay = _async.Delay(SkipPromptDuration, () =>
        {
            _promptHideDelay = null;
            if (!_lifetime.IsActive) return;
            _skipRevealer.RevealChild = false;
            _session.DismissSponsorBlockPrompt();
        });
    }

    private void HideManualPrompt()
    {
        ClearPromptTimeout();
        _skipRevealer.RevealChild = false;
        if (!_skipRevealer.ChildRevealed) _skipRevealer.SetVisible(false);
        ClearSkipButtonColor();
    }

    private void ClearPromptTimeout()
    {
        _promptHideDelay?.Cancel();
        _promptHideDelay = null;
    }

    private void SetSkipButtonColor(string category)
    {
        ClearSkipButtonColor();
        var colorClass = PlayerSponsorBlockState.GetSponsorBlockButtonColorClass(category);
        _skipButton.AddCssClass(colorClass);
        _skipButtonColorClass = colorClass;
    }

    private void ClearSkipButtonColor()
    {
        if (_skipButtonColorClass is null) return;
        _skipButton.RemoveCssClass(_skipButtonColorClass);
        _skipButtonColorClass = null;
    }
}