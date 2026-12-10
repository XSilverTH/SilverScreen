using Giral;
using Gtk;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Surface;

/// <summary>
///     Encapsulates the OpenGL GLArea surface, hardware offload, and libmpv render scheduling.
///     Explicit native OpenGL/libmpv renderer lifecycle (<c>MakeCurrent</c>/<c>InitializeRenderer</c>/
///     <c>ShutdownRenderer</c>)
///     is intentionally preserved here.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerSurfaceView(LibMpvPlayer player) : View<GraphicsOffload>
{
    private int _surfacePixelHeight;
    private int _surfacePixelWidth;

    public bool IsRendererReady { get; private set; }

    public event EventHandler? Realized;
    public event EventHandler? Unrealized;
    public event EventHandler<string>? PlaybackFailed;

    protected override void OnInitialized()
    {
        player.RenderRequested += OnRenderRequested;
        Lifetime.OnRetire(() =>
        {
            player.RenderRequested -= OnRenderRequested;
            Realized = null;
            Unrealized = null;
            PlaybackFailed = null;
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

    private void OnRenderRequested(object? sender, EventArgs args)
    {
        if (!IsRetired)
            PlayerSurface.QueueRender();
    }

    private void OnSurfaceResize(GLArea sender, GLArea.ResizeSignalArgs args)
    {
        _surfacePixelWidth = args.Width;
        _surfacePixelHeight = args.Height;
    }

    private void OnSurfaceRealize()
    {
        PlayerSurface.MakeCurrent();
        if (PlayerSurface.GetError() is not null)
        {
            PlaybackFailed?.Invoke(this, "Unable to create an OpenGL context for embedded playback.");
            return;
        }

        player.InitializeRenderer();
        IsRendererReady = true;
        Realized?.Invoke(this, EventArgs.Empty);
    }

    private void OnSurfaceUnrealize()
    {
        PlayerSurface.MakeCurrent();
        player.ShutdownRenderer();
        IsRendererReady = false;
        _surfacePixelWidth = 0;
        _surfacePixelHeight = 0;
        Unrealized?.Invoke(this, EventArgs.Empty);
    }

    private bool OnSurfaceRender(GLArea sender, GLArea.RenderSignalArgs args)
    {
        if (IsRetired || !IsRendererReady)
            return false;

        var width = _surfacePixelWidth > 0
            ? _surfacePixelWidth
            : PlayerSurface.GetAllocatedWidth() * PlayerSurface.GetScaleFactor();
        var height = _surfacePixelHeight > 0
            ? _surfacePixelHeight
            : PlayerSurface.GetAllocatedHeight() * PlayerSurface.GetScaleFactor();

        player.Render(width, height);
        return true;
    }
}