using Giral;
using GObject;
using Gtk;
using SilverScreen.Browsing.Components;
using SilverScreen.Browsing.Posts;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelHeaderView : View<Revealer>
{
    private const double CollapseThreshold = 50.0, TopRevealThreshold = 1.0, TopHoverZoneThreshold = 40.0;
    private const long LayoutStabilizationMs = 350;
    private bool _isHeaderCollapsed, _isUserScrollingUp;
    private long _lastHeaderStateChangeTicks, _lastScrollDownTicks, _lastUserScrollTicks;
    private double _lastScrollY;
    private Adjustment? _activeVadjustment;
    private Adjustment? _videosVadjustment;
    private Adjustment? _postsVadjustment;

    public void AttachVideoList(VideoListView videoList)
    {
        ArgumentNullException.ThrowIfNull(videoList);

        if (ControlsHost.MountedView is ChannelControlsBarView controlsBar)
            controlsBar.SetBatchSizeProvider(videoList.GetBatchSize);

        _videosVadjustment = videoList.Vadjustment;
        _activeVadjustment ??= _videosVadjustment;
        AttachScrollTracking(videoList.ScrolledWindow, videoList.Vadjustment);
    }

    public void AttachPostsList(ChannelPostsListView postsList)
    {
        ArgumentNullException.ThrowIfNull(postsList);

        _postsVadjustment = postsList.Vadjustment;
        AttachScrollTracking(postsList.ScrolledWindow, postsList.Vadjustment);
    }

    public void SetActiveSection(ChannelSection section)
    {
        _activeVadjustment = section switch
        {
            ChannelSection.Posts => _postsVadjustment,
            ChannelSection.Videos => _videosVadjustment,
            _ => null
        };
        SetHeaderCollapsed(false);
    }

    private void AttachScrollTracking(ScrolledWindow scrolledWindow, Adjustment? vadjustment)
    {
        if (vadjustment is not null)
        {
            SignalHandler<Adjustment> onChanged = OnScrollValueChanged;
            vadjustment.OnValueChanged += onChanged;
            Lifetime.OnRetire(() => vadjustment.OnValueChanged -= onChanged);
        }

        var scrollController = EventControllerScroll.New(EventControllerScrollFlags.Vertical);
        scrollController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerScroll, EventControllerScroll.ScrollSignalArgs, bool> onScroll =
            OnScrollEvent;
        scrollController.OnScroll += onScroll;
        scrolledWindow.AddController(scrollController);
        Lifetime.OnRetire(() =>
        {
            scrollController.OnScroll -= onScroll;
            scrolledWindow.RemoveController(scrollController);
        });

        var motionController = EventControllerMotion.New();
        motionController.SetPropagationPhase(PropagationPhase.Capture);
        SignalHandler<EventControllerMotion, EventControllerMotion.EnterSignalArgs> enterHandler =
            (_, e) => CheckHoverReveal(e.Y);
        SignalHandler<EventControllerMotion, EventControllerMotion.MotionSignalArgs> motionHandler =
            (_, e) => CheckHoverReveal(e.Y);
        motionController.OnEnter += enterHandler;
        motionController.OnMotion += motionHandler;
        scrolledWindow.AddController(motionController);
        Lifetime.OnRetire(() =>
        {
            motionController.OnEnter -= enterHandler;
            motionController.OnMotion -= motionHandler;
            scrolledWindow.RemoveController(motionController);
        });
    }

    public void SetHeaderCollapsed(bool collapsed)
    {
        if (IsRetired)
            return;

        _isHeaderCollapsed = collapsed;
        Root.RevealChild = !collapsed;
        _lastHeaderStateChangeTicks = Environment.TickCount64;
        if (_activeVadjustment is not null)
            _lastScrollY = _activeVadjustment.Value;
    }

    private bool OnScrollEvent(EventControllerScroll sender, EventControllerScroll.ScrollSignalArgs args)
    {
        if (IsRetired)
            return false;

        switch (args.Dy)
        {
            case < -0.01:
                _isUserScrollingUp = true;
                _lastUserScrollTicks = Environment.TickCount64;
                break;
            case > 0.01:
                _isUserScrollingUp = false;
                _lastUserScrollTicks = _lastScrollDownTicks = Environment.TickCount64;
                break;
        }

        return false;
    }

    private void OnScrollValueChanged(object? sender, EventArgs args)
    {
        if (IsRetired || _activeVadjustment is null || !ReferenceEquals(sender, _activeVadjustment))
            return;

        var currentY = _activeVadjustment.Value;
        var now = Environment.TickCount64;
        if (now - _lastHeaderStateChangeTicks < LayoutStabilizationMs)
        {
            _lastScrollY = currentY;
            return;
        }

        if (!_isHeaderCollapsed)
        {
            if (currentY > CollapseThreshold && currentY > _lastScrollY)
                SetHeaderCollapsed(true);
        }
        else
        {
            var reachesTop = currentY <= TopRevealThreshold;
            var userMovingUp = currentY < _lastScrollY || (_isUserScrollingUp && now - _lastUserScrollTicks < 500);
            if (reachesTop && userMovingUp)
                SetHeaderCollapsed(false);
        }

        _lastScrollY = currentY;
    }

    private void CheckHoverReveal(double y)
    {
        if (IsRetired || !_isHeaderCollapsed)
            return;

        var now = Environment.TickCount64;
        if (now - _lastHeaderStateChangeTicks < LayoutStabilizationMs || now - _lastScrollDownTicks < 300)
            return;

        if (y is >= 0 and <= TopHoverZoneThreshold)
            SetHeaderCollapsed(false);
    }
}