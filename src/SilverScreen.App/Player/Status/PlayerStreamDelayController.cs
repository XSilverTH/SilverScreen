using Giral;

namespace SilverScreen.Player.Status;

/// <summary>
///     Tracks YouTube stream delay countdowns from <see cref="PlayerViewModel.StreamDelayDetected" />
///     and notifies listeners with normalized progress updates.
/// </summary>
internal sealed class PlayerStreamDelayController
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(33); // ~30 FPS
    private readonly AsyncScope _async;
    private readonly LifetimeScope _lifetime;
    private readonly Action<bool, double> _onChanged;
    private readonly PlayerStreamDelayState _state;
    private IDisposable? _tickInterval;

    public PlayerStreamDelayController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        PlayerViewModel viewModel,
        Action<bool, double> onChanged,
        PlayerStreamDelayState? state = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
        _state = state ?? new PlayerStreamDelayState();

        viewModel.StreamDelayDetected += OnStreamDelayDetected;

        _lifetime.OnRetire(() =>
        {
            CancelTimer();
            viewModel.StreamDelayDetected -= OnStreamDelayDetected;
            _state.Reset();
        });
    }

    public void Reset()
    {
        var hadActivity = _state.IsActive || _tickInterval is not null;
        CancelTimer();
        _state.Reset();
        if (!hadActivity) return;

        _onChanged(false, 0.0);
    }

    private void OnStreamDelayDetected(TimeSpan delay)
    {
        _async.Post(() => StartDelay(delay));
    }

    private void StartDelay(TimeSpan delay)
    {
        if (!_lifetime.IsActive || delay <= TimeSpan.Zero) return;

        CancelTimer();
        _state.Start(delay);
        _onChanged(true, 0.0);

        _tickInterval = _async.Repeat(TickInterval, OnTick);
    }

    private void OnTick()
    {
        if (!_lifetime.IsActive || !_state.IsActive)
        {
            CancelTimer();
            return;
        }

        var (fraction, _, isComplete) = _state.Update();
        if (isComplete)
        {
            CancelTimer();
            _onChanged(false, 1.0);
            return;
        }

        _onChanged(true, fraction);
    }

    private void CancelTimer()
    {
        _tickInterval?.Dispose();
        _tickInterval = null;
    }
}
