using Giral;
using GObject;
using Gtk;

namespace SilverScreen.Player.Surface;

/// <summary>
///     Encapsulates the OpenGL GLArea surface, hardware offload, libmpv render scheduling,
///     and direct video-surface mouse interactions (right-click play/pause, double-click fullscreen,
///     scroll volume).
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerSurfaceView(PlayerViewModel viewModel) : View<GraphicsOffload>
{
    private int _surfacePixelHeight;
    private int _surfacePixelWidth;

    public bool IsRendererReady { get; private set; }

    public event EventHandler? DoubleClicked;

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

        var scroll = EventControllerScroll.New(EventControllerScrollFlags.Vertical | EventControllerScrollFlags.Discrete);
        ReturningSignalHandler<EventControllerScroll, EventControllerScroll.ScrollSignalArgs, bool> onScroll =
            OnSurfaceScroll;
        scroll.OnScroll += onScroll;
        PlayerSurface.AddController(scroll);

        Lifetime.OnRetire(() =>
        {
            viewModel.Engine.RenderRequested -= OnRenderRequested;
            primaryClick.OnPressed -= onPrimaryPressed;
            PlayerSurface.RemoveController(primaryClick);
            secondaryClick.OnPressed -= onSecondaryPressed;
            PlayerSurface.RemoveController(secondaryClick);
            scroll.OnScroll -= onScroll;
            PlayerSurface.RemoveController(scroll);
            DoubleClicked = null;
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
        if (!IsRetired)
            PlayerSurface.QueueRender();
    }

    private void OnSurfaceResize(GLArea.ResizeSignalArgs args)
    {
        _surfacePixelWidth = args.Width;
        _surfacePixelHeight = args.Height;
    }

    private void OnSurfaceRealize()
    {
        PlayerSurface.MakeCurrent();
        if (PlayerSurface.GetError() is not null)
        {
            viewModel.EndSession(stopEngine: false);
            return;
        }

        viewModel.Engine.InitializeRenderer();
        IsRendererReady = true;
        viewModel.NotifyRendererReady();
    }

    private void OnSurfaceUnrealize()
    {
        PlayerSurface.MakeCurrent();
        viewModel.Engine.ShutdownRenderer();
        IsRendererReady = false;
        _surfacePixelWidth = 0;
        _surfacePixelHeight = 0;
        viewModel.NotifyRendererUnrealized();
    }

    private bool OnSurfaceRender()
    {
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
}
