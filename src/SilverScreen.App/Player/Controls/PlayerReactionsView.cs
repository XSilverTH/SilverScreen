using Giral;
using Gtk;
using SilverScreen.Core.Player;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Encapsulates like and dislike reaction buttons, count labels, and engagement state.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerReactionsView(PlaybackSession session) : View<Box>
{
    protected override void OnInitialized()
    {
        _ = new PlayerEngagementController(
            Lifetime,
            ViewAsync,
            session,
            PlayerLikeButton,
            PlayerLikeImage,
            PlayerLikesLabel,
            PlayerDislikeButton,
            PlayerDislikeImage,
            PlayerDislikesLabel);
    }

    private void OnLikeButtonClicked()
    {
        session.SubmitVote(VideoVote.Like);
    }

    private void OnDislikeButtonClicked()
    {
        session.SubmitVote(VideoVote.Dislike);
    }
}