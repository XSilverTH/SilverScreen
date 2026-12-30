using Giral;
using Gtk;
using SilverScreen.Common;

namespace SilverScreen.Player.Status;

/// <summary>
///     Unified player loading, buffering, and stream-delay indicator reactively bound to
///     <see cref="PlayerViewModel" />. Uses a circular progress ring when determinate progress
///     is available (ad-block delay or buffering percentage) and the standard spinner otherwise.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerLoadingView(PlayerViewModel viewModel) : View<Box>
{
    private const string SpinnerPage = "spinner";
    private const string ProgressPage = "progress";

    private PlayerLoadingState _loading = PlayerLoadingState.Idle;
    private CircularProgressRing? _progressRing;
    private PlayerStreamDelayController? _streamDelayController;
    private bool _delayActive;
    private double _delayFraction;

    protected override void OnInitialized()
    {
        _progressRing = new CircularProgressRing(
            PlayerProgressRing,
            Lifetime,
            lineWidth: 8.0,
            trackAlpha: 0.15,
            useLightTrack: true,
            minimumActiveFraction: 0.0,
            initialTone: CircularProgressTone.Light,
            maxDiameter: 64.0,
            padding: 0.0);

        _streamDelayController = new PlayerStreamDelayController(
            Lifetime, ViewAsync, viewModel, OnStreamDelayChanged);

        ViewBindings.For(viewModel).Observe(static vm => vm.Loading, ApplyLoading);
    }

    private void ApplyLoading(PlayerLoadingState loading)
    {
        _loading = loading;
        if (!loading.IsLoading)
            _streamDelayController?.Reset();

        UpdateVisualState();
    }

    private void OnStreamDelayChanged(bool isActive, double fraction)
    {
        _delayActive = isActive;
        _delayFraction = fraction;

        UpdateVisualState();
    }

    private void UpdateVisualState()
    {
        var visible = _loading.IsLoading || _loading.IsBuffering;
        PlayerLoadingIndicator.SetVisible(visible);

        if (!visible)
            return;

        if (_loading.IsLoading && _delayActive)
        {
            _progressRing?.SetProgress(_delayFraction, CircularProgressTone.Light);
            PlayerIndicatorStack.VisibleChildName = ProgressPage;
            return;
        }

        if (!_loading.IsLoading && _loading.IsBuffering && _loading.BufferingPercent > 0)
        {
            _progressRing?.SetProgress(_loading.BufferingPercent / 100.0, CircularProgressTone.Light);
            PlayerIndicatorStack.VisibleChildName = ProgressPage;
            return;
        }

        PlayerIndicatorStack.VisibleChildName = SpinnerPage;
    }
}
