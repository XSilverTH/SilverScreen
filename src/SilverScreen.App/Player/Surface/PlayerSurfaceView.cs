using Gdk;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Core.Common;
using Constants = GLib.Constants;
using Functions = GLib.Functions;

namespace SilverScreen.Player.Surface;

/// <summary>
///     Encapsulates the OpenGL GLArea surface, hardware offload, libmpv render scheduling,
///     and direct video-surface mouse interactions (right-click play/pause, double-click fullscreen,
///     scroll volume).
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerSurfaceView(PlayerViewModel viewModel) : View<GraphicsOffload>
{
    private const long DefaultRefreshIntervalUs = 16_667;
    private const long PostVsyncWakeBiasUs = 500;
    private static readonly ILogger Logger = Log.ForContext<PlayerSurfaceView>();

    private uint _renderTickId;
    private uint _renderTimeoutId;
    private long _scheduledTargetUs;
    private int _surfacePixelHeight;
    private int _surfacePixelWidth;

    public bool IsRendererReady { get; private set; }

    public event EventHandler? DoubleClicked;
    public event EventHandler? SurfaceResized;

    protected override void OnInitialized()
    {
        viewModel.Engine.RenderRequested += OnRenderRequested;

        var primaryClick = GestureClick.New();
        primaryClick.Button = 1;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onPrimaryPressed = OnPrimaryPressed;
        primaryClick.OnPressed += onPrimaryPressed;
        PlayerSurface.AddController(primaryClick);

        var secondaryClick = GestureClick.New();
        secondaryClick.Button = 3;
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onSecondaryPressed = OnSecondaryPressed;
        secondaryClick.OnPressed += onSecondaryPressed;
        PlayerSurface.AddController(secondaryClick);

        var scroll =
            EventControllerScroll.New(EventControllerScrollFlags.Vertical | EventControllerScrollFlags.Discrete);
        ReturningSignalHandler<EventControllerScroll, EventControllerScroll.ScrollSignalArgs, bool> onScroll =
            OnSurfaceScroll;
        scroll.OnScroll += onScroll;
        PlayerSurface.AddController(scroll);

        Lifetime.OnRetire(() =>
        {
            CancelScheduledRender();
            viewModel.Engine.RenderRequested -= OnRenderRequested;
            primaryClick.OnPressed -= onPrimaryPressed;
            PlayerSurface.RemoveController(primaryClick);
            secondaryClick.OnPressed -= onSecondaryPressed;
            PlayerSurface.RemoveController(secondaryClick);
            scroll.OnScroll -= onScroll;
            PlayerSurface.RemoveController(scroll);
            DoubleClicked = null;
            SurfaceResized = null;
        });
    }

    public void GrabFocus()
    {
        PlayerSurface.GrabFocus();
    }

    public void MakeCurrent()
    {
        PlayerSurface.MakeCurrent();
    }

    private void OnPrimaryPressed(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        if (IsRetired || !viewModel.HasMedia) return;

        PlayerSurface.GrabFocus();
        if (args.NPress == 2)
            DoubleClicked?.Invoke(this, EventArgs.Empty);
    }

    private void OnSecondaryPressed(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        if (IsRetired || !viewModel.HasMedia || args.NPress != 1) return;

        PlayerSurface.GrabFocus();
        viewModel.TogglePause();
    }

    private bool OnSurfaceScroll(EventControllerScroll sender, EventControllerScroll.ScrollSignalArgs args)
    {
        if (IsRetired || !viewModel.HasMedia || Math.Abs(args.Dy) < 0.01)
            return false;

        viewModel.AdjustVolume(args.Dy < 0 ? 5 : -5);
        return true;
    }

    private void OnRenderRequested(object? sender, EventArgs args)
    {
        if (IsRetired)
            return;

        CancelScheduledRender();

        if (!IsRendererReady || !PlayerSurface.GetRealized())
        {
            PlayerSurface.QueueRender();
            return;
        }

        PlayerSurface.MakeCurrent();
        if (PlayerSurface.GetError() is not null)
        {
            PlayerSurface.QueueRender();
            return;
        }

        var delayUs = viewModel.Engine.GetNextFrameDelayMicroseconds();
        if (delayUs is not > 0)
        {
            PlayerSurface.QueueRender();
            return;
        }

        var frameClock = PlayerSurface.GetFrameClock();
        if (frameClock is null)
        {
            PlayerSurface.QueueRender();
            return;
        }

        var nowUs = Functions.GetMonotonicTime();
        var targetUs = nowUs + delayUs.Value;
        frameClock.GetRefreshInfo(nowUs, out var refreshIntervalUs, out var nextPresentationUs);

        var schedule = ComputeFrameSchedule(nowUs, targetUs, refreshIntervalUs, nextPresentationUs);
        switch (schedule.Kind)
        {
            case FrameScheduleKind.RenderNow:
                PlayerSurface.QueueRender();
                break;
            case FrameScheduleKind.WaitTimeout:
                _scheduledTargetUs = targetUs;
                _renderTimeoutId = Functions.TimeoutAdd(
                    Constants.PRIORITY_DEFAULT,
                    schedule.DelayMs,
                    OnScheduledRenderTimeout);
                break;
            case FrameScheduleKind.WaitNextTick:
                _scheduledTargetUs = targetUs;
                _renderTickId = PlayerSurface.AddTickCallback(OnScheduledRenderTick);
                break;
        }
    }

    private bool OnScheduledRenderTimeout()
    {
        _renderTimeoutId = 0;
        if (IsRetired || !IsRendererReady)
            return false;

        var frameClock = PlayerSurface.GetFrameClock();
        if (frameClock is null)
        {
            _scheduledTargetUs = 0;
            PlayerSurface.QueueRender();
            return false;
        }

        var nowUs = Functions.GetMonotonicTime();
        frameClock.GetRefreshInfo(nowUs, out var refreshIntervalUs, out var nextPresentationUs);
        var schedule = ComputeFrameSchedule(nowUs, _scheduledTargetUs, refreshIntervalUs, nextPresentationUs);

        switch (schedule.Kind)
        {
            case FrameScheduleKind.RenderNow:
                _scheduledTargetUs = 0;
                PlayerSurface.QueueRender();
                break;
            case FrameScheduleKind.WaitTimeout when schedule.DelayMs > 1:
                _renderTimeoutId = Functions.TimeoutAdd(
                    Constants.PRIORITY_DEFAULT,
                    schedule.DelayMs,
                    OnScheduledRenderTimeout);
                break;
            default:
                _renderTickId = PlayerSurface.AddTickCallback(OnScheduledRenderTick);
                break;
        }

        return false;
    }

    private bool OnScheduledRenderTick(Widget widget, FrameClock frameClock)
    {
        if (IsRetired || !IsRendererReady)
        {
            _renderTickId = 0;
            _scheduledTargetUs = 0;
            return false;
        }

        var nowUs = Functions.GetMonotonicTime();
        frameClock.GetRefreshInfo(nowUs, out var refreshIntervalUs, out var nextPresentationUs);
        var predictedPresentationUs = frameClock.GetCurrentTimings()?.GetPredictedPresentationTime() ?? 0;
        if (predictedPresentationUs > nowUs)
            nextPresentationUs = predictedPresentationUs;

        if (!ShouldRenderOnTick(nowUs, _scheduledTargetUs, refreshIntervalUs, nextPresentationUs))
            return true;

        _renderTickId = 0;
        _scheduledTargetUs = 0;
        PlayerSurface.QueueRender();
        return false;
    }

    private void CancelScheduledRender()
    {
        if (_renderTimeoutId != 0)
        {
            Functions.SourceRemove(_renderTimeoutId);
            _renderTimeoutId = 0;
        }

        if (_renderTickId != 0)
        {
            PlayerSurface.RemoveTickCallback(_renderTickId);
            _renderTickId = 0;
        }

        _scheduledTargetUs = 0;
    }

    internal static FrameScheduleDecision ComputeFrameSchedule(
        long nowUs,
        long targetUs,
        long refreshIntervalUs,
        long nextPresentationUs)
    {
        var refresh = refreshIntervalUs > 0 ? refreshIntervalUs : DefaultRefreshIntervalUs;
        var nextPres = nextPresentationUs > nowUs ? nextPresentationUs : nowUs + refresh;

        if (targetUs <= nowUs || targetUs <= nextPres + refresh / 2)
            return new FrameScheduleDecision(FrameScheduleKind.RenderNow);

        var steps = Math.Max(1L, (long)Math.Round((targetUs - nextPres) / (double)refresh));
        var bestPresentationUs = nextPres + steps * refresh;
        var wakeAtUs = bestPresentationUs - refresh + PostVsyncWakeBiasUs;
        var waitUs = wakeAtUs - nowUs;

        if (waitUs <= 1000)
            return new FrameScheduleDecision(FrameScheduleKind.WaitNextTick);

        var delayMs = (uint)Math.Max(1L, waitUs / 1000);
        return new FrameScheduleDecision(FrameScheduleKind.WaitTimeout, delayMs);
    }

    internal static bool ShouldRenderOnTick(
        long nowUs,
        long targetUs,
        long refreshIntervalUs,
        long nextPresentationUs)
    {
        var refresh = refreshIntervalUs > 0 ? refreshIntervalUs : DefaultRefreshIntervalUs;
        var nextPres = nextPresentationUs > nowUs ? nextPresentationUs : nowUs + refresh;
        return targetUs <= nowUs || targetUs <= nextPres + refresh / 2;
    }

    private void OnSurfaceResize(GLArea.ResizeSignalArgs args)
    {
        _surfacePixelWidth = args.Width;
        _surfacePixelHeight = args.Height;
        SurfaceResized?.Invoke(this, EventArgs.Empty);
    }

    private void OnSurfaceRealize()
    {
        if (viewModel.Engine.IsInitialized)
        {
            InitializeSurfaceRenderer();
            return;
        }

        InitializeSurfaceRendererAsync().FireAndForget(Logger);
    }

    private async Task InitializeSurfaceRendererAsync()
    {
        await viewModel.Engine.EnsureInitializedAsync().ConfigureAwait(false);
        if (IsRetired)
            return;

        ViewAsync.Post(() =>
        {
            if (IsRetired || IsRendererReady || !PlayerSurface.GetRealized())
                return;

            InitializeSurfaceRenderer();
        });
    }

    private void InitializeSurfaceRenderer()
    {
        PlayerSurface.MakeCurrent();
        if (PlayerSurface.GetError() is not null)
        {
            viewModel.EndSession(false);
            return;
        }

        viewModel.Engine.InitializeRenderer();
        IsRendererReady = true;
        viewModel.NotifyRendererReady();
    }

    private void OnSurfaceUnrealize()
    {
        CancelScheduledRender();
        PlayerSurface.MakeCurrent();
        viewModel.Engine.ShutdownRenderer();
        IsRendererReady = false;
        _surfacePixelWidth = 0;
        _surfacePixelHeight = 0;
        viewModel.NotifyRendererUnrealized();
    }

    private bool OnSurfaceRender()
    {
        CancelScheduledRender();
        if (IsRetired || !IsRendererReady)
            return false;

        var width = _surfacePixelWidth > 0
            ? _surfacePixelWidth
            : PlayerSurface.GetAllocatedWidth() * PlayerSurface.GetScaleFactor();
        var height = _surfacePixelHeight > 0
            ? _surfacePixelHeight
            : PlayerSurface.GetAllocatedHeight() * PlayerSurface.GetScaleFactor();

        viewModel.Engine.Render(width, height);
        return true;
    }

    internal enum FrameScheduleKind
    {
        RenderNow,
        WaitTimeout,
        WaitNextTick
    }

    internal readonly record struct FrameScheduleDecision(FrameScheduleKind Kind, uint DelayMs = 0);
}