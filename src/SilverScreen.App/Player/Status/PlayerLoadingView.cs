using Giral;
using Gtk;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Status;

/// <summary>
///     Encapsulates the player loading spinner, YouTube stream delay indicator, and buffering pill badge.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerLoadingView(LibMpvPlayer player) : View<Box>
{
    private int _bufferingPercent = -1;
    private bool? _isBuffering;
    private bool? _isLoading;
    private PlayerStreamDelayController? _streamDelayController;

    protected override void OnInitialized()
    {
        _streamDelayController = new PlayerStreamDelayController(
            Lifetime, ViewAsync, player, PlayerDelayRevealer, PlayerDelayBar);
    }

    public void SetLoading(bool loading)
    {
        if (_isLoading == loading && !(_isBuffering == true && loading))
            return;

        _isLoading = loading;
        if (!loading)
            _streamDelayController?.Reset();
        else if (_isBuffering == true)
            SetBuffering(false, 0);

        PlayerLoadingIndicator.SetVisible(loading);
    }

    public void SetBuffering(bool buffering, int percent)
    {
        if (_isBuffering == buffering && (!buffering || _bufferingPercent == percent))
            return;

        _isBuffering = buffering;
        _bufferingPercent = buffering ? percent : -1;

        if (buffering)
        {
            if (_isLoading == true)
            {
                _isLoading = false;
                PlayerLoadingIndicator.SetVisible(false);
            }

            PlayerBufferingLabel.SetText(percent > 0 ? $"Buffering {percent}%" : "Buffering…");
            PlayerBufferingIndicator.SetVisible(true);
        }
        else
        {
            PlayerBufferingIndicator.SetVisible(false);
        }
    }

    public void Reset()
    {
        _streamDelayController?.Reset();
        if (_isLoading != false)
        {
            _isLoading = false;
            PlayerLoadingIndicator.SetVisible(false);
        }

        if (_isBuffering != false)
        {
            _isBuffering = false;
            _bufferingPercent = -1;
            PlayerBufferingIndicator.SetVisible(false);
        }
    }
}
