using Giral;
using Gtk;

namespace SilverScreen.Player.Status;

/// <summary>
///     Player loading spinner, YouTube stream delay indicator, and buffering pill badge
///     reactively bound to <see cref="PlayerViewModel" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerLoadingView(PlayerViewModel viewModel) : View<Box>
{
    private PlayerStreamDelayController? _streamDelayController;

    protected override void OnInitialized()
    {
        _streamDelayController = new PlayerStreamDelayController(
            Lifetime, ViewAsync, viewModel, PlayerDelayRevealer, PlayerDelayBar);

        ViewBindings.For(viewModel).Observe(static vm => vm.Loading, ApplyLoading);
    }

    private void ApplyLoading(PlayerLoadingState loading)
    {
        if (!loading.IsLoading)
            _streamDelayController?.Reset();

        PlayerLoadingIndicator.SetVisible(loading.IsLoading);

        if (loading.IsBuffering)
        {
            PlayerBufferingLabel.SetText(loading.BufferingPercent > 0
                ? $"Buffering {loading.BufferingPercent}%"
                : "Buffering…");
            PlayerBufferingIndicator.SetVisible(true);
        }
        else
        {
            PlayerBufferingIndicator.SetVisible(false);
        }
    }
}
