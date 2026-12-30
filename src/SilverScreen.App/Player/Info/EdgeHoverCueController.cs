using Giral;
using Gtk;

namespace SilverScreen.Player.Info;

internal static class PlayerCueGeometry
{
    private const double CueTriggerDistance = 80;
    private const double CueActiveDistance = 140;
    private const double CueEdgeMargin = 80;

    public static bool IsCommentsCueActive(double x, double y, double width, double height, bool isCurrentlyActive)
    {
        return width > 0 && height > 0 && IsEdgeZoneActive(x, y, height, isCurrentlyActive);
    }

    public static bool IsInfoCueActive(double x, double y, double width, double height, bool isCurrentlyActive)
    {
        return width > 0 && height > 0 && IsEdgeZoneActive(height - y, x, width, isCurrentlyActive);
    }

    private static bool IsEdgeZoneActive(double edgeDist, double crossCoord, double crossSpan, bool isActive)
    {
        var margin = Math.Min(CueEdgeMargin, crossSpan / 4d);
        var threshold = isActive ? CueActiveDistance : CueTriggerDistance;
        return edgeDist >= 0 && edgeDist <= threshold && crossCoord >= margin && crossCoord <= crossSpan - margin;
    }
}

/// <summary>
///     Drives the slide-in/slide-out visibility and CSS <c>.revealed</c> transition
///     for an edge-hover player cue button.
/// </summary>
internal sealed class EdgeHoverCueController(
    Widget widget,
    AsyncScope viewAsync,
    Func<bool> isRetired,
    Func<double, double, double, double, bool, bool> isInZone,
    Action<bool>? setVisible = null)
{
    private static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(200);

    private bool _active;
    private ScopedDelay? _hideDelay;
    private uint _revealTickId;

    public void UpdatePointer(double x, double y, double width, double height, bool canShow)
    {
        if (!canShow || width <= 0 || height <= 0)
        {
            ClearPointer();
            return;
        }

        var inZone = isInZone(x, y, width, height, _active);
        if (_active == inZone)
            return;

        _active = inZone;
        if (inZone)
            StartShowTransition();
        else
            StartHideTransition();
    }

    public void ClearPointer()
    {
        if (!_active)
            return;

        _active = false;
        StartHideTransition();
    }

    public void HideImmediate()
    {
        CancelPending();
        _active = false;
        widget.RemoveCssClass("revealed");
        SetWidgetVisible(false);
    }

    public void CancelPending()
    {
        _hideDelay?.Cancel();
        _hideDelay = null;

        if (_revealTickId == 0)
            return;
        widget.RemoveTickCallback(_revealTickId);
        _revealTickId = 0;
    }

    private void StartShowTransition()
    {
        CancelPending();
        var wasVisible = widget.GetVisible();
        SetWidgetVisible(true);

        if (wasVisible)
        {
            widget.AddCssClass("revealed");
            return;
        }

        // Wait one painted frame at the hidden transform before toggling .revealed so GTK starts the transition.
        var waitedInitialFrame = false;
        _revealTickId = widget.AddTickCallback((w, _) =>
        {
            if (!waitedInitialFrame)
            {
                waitedInitialFrame = true;
                return true;
            }

            _revealTickId = 0;
            if (!isRetired() && _active)
                w.AddCssClass("revealed");
            return false;
        });
    }

    private void StartHideTransition()
    {
        CancelPending();
        var wasRevealed = widget.HasCssClass("revealed");
        widget.RemoveCssClass("revealed");

        if (!widget.GetVisible() || !wasRevealed)
        {
            SetWidgetVisible(false);
            return;
        }

        _hideDelay = viewAsync.Delay(SlideDuration, () =>
        {
            _hideDelay = null;
            if (!isRetired() && !_active)
                SetWidgetVisible(false);
        });
    }

    private void SetWidgetVisible(bool visible)
    {
        if (setVisible is not null)
            setVisible(visible);
        else
            widget.SetVisible(visible);
    }
}