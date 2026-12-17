using Giral;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Player;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Like and dislike reaction buttons reactively bound to <see cref="PlayerViewModel.Engagement" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerReactionsView(PlayerViewModel viewModel) : View<Box>
{
    protected override void OnInitialized()
    {
        ViewBindings.For(viewModel).Observe(static vm => vm.Engagement, ApplyEngagement);
    }

    private void ApplyEngagement(PlayerEngagementState state)
    {
        PlayerLikesLabel.SetVisible(true);
        PlayerLikesLabel.SetText(state.Engagement?.Likes is { } likes
            ? PresentationFormatting.FormatCount(likes)
            : "—");

        PlayerDislikesLabel.SetVisible(state.RydEnabled);
        if (state.RydEnabled)
            PlayerDislikesLabel.SetText(state.Engagement?.Dislikes is { } dislikes
                ? PresentationFormatting.FormatCount(dislikes)
                : "—");

        var isLiked = state.RatingState == YouTubeRatingState.Like;
        var isDisliked = state.RatingState == YouTubeRatingState.Dislike;

        PlayerLikeImage.SetFromResource(isLiked
            ? "/giral/SilverScreen/Assets/liked-symbolic.svg"
            : "/giral/SilverScreen/Assets/like-symbolic.svg");
        if (isLiked) PlayerLikeButton.AddCssClass("accent");
        else PlayerLikeButton.RemoveCssClass("accent");

        PlayerDislikeImage.SetFromResource(isDisliked
            ? "/giral/SilverScreen/Assets/disliked-symbolic.svg"
            : "/giral/SilverScreen/Assets/dislike-symbolic.svg");

        PlayerLikeButton.SetSensitive(state.CanVote);
        PlayerDislikeButton.SetSensitive(state.CanVote);
    }

    private void OnLikeButtonClicked()
    {
        viewModel.SubmitVote(VideoVote.Like);
    }

    private void OnDislikeButtonClicked()
    {
        viewModel.SubmitVote(VideoVote.Dislike);
    }
}
