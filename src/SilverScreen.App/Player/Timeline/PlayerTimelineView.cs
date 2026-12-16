using Giral;
using Gtk;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Timeline;

/// <summary>
///     Encapsulates the timeline scale, drag scrubbing cue, chapter markers, and time display labels.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerTimelineView(
    LibMpvPlayer player,
    PlayerFeatureBridge bridge)
    : View<Box>
{
    private PlayerChapterOverlay? _chapterOverlay;
    private PlayerTimelineController? _timelineController;

    public Scale TimelineScale => PlayerTimeline;
    public Overlay TimelineOverlay => PlayerTimelineOverlay;
    public bool IsScrubbing => _timelineController?.IsScrubbing ?? false;

    protected override void OnInitialized()
    {
        _timelineController = new PlayerTimelineController(
            Lifetime,
            ViewAsync,
            PlayerTimeline,
            PlayerTimelineOverlay,
            PlayerScrubCue,
            PlayerScrubTimeLabel,
            PlayerScrubDeltaLabel,
            PlayerScrubChapterLabel,
            PlayerPositionLabel,
            PlayerDurationLabel,
            player.SeekAbsolute,
            () => bridge.RegisterChromeActivity(),
            player.SetPaused);

        _chapterOverlay = new PlayerChapterOverlay(
            Lifetime,
            PlayerTimelineOverlay,
            PlayerTimeline,
            () => _timelineController.PlaybackPosition,
            pos => player.SeekAbsolute(pos),
            () => bridge.RegisterChromeActivity());
    }

    public void UpdatePosition(LibMpvPlaybackState state, bool updateWidgets = true)
    {
        _timelineController?.UpdatePosition(state, updateWidgets);
    }

    public void UpdateChapters(IReadOnlyList<LibMpvChapter> chapters, TimeSpan duration, bool layoutNow = true)
    {
        _chapterOverlay?.Update(chapters, duration, layoutNow);
    }

    public void SetExpectedMedia(TimeSpan duration, bool isLive)
    {
        _timelineController?.SetExpectedMedia(duration, isLive);
    }

    public void Reset()
    {
        _timelineController?.Reset();
        _chapterOverlay?.Update([], TimeSpan.Zero);
    }

    public void LayoutChapters()
    {
        _chapterOverlay?.Layout();
    }

    public void SeekAbsolute(double position, bool exact = true)
    {
        _timelineController?.SeekAbsolute(position, exact);
    }

    public void CancelScrubbing()
    {
        _timelineController?.CancelScrubbing();
    }
}