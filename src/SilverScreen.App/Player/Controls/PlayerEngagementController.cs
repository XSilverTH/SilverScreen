using Giral;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Lightweight presentation controller that binds UI like/dislike buttons and labels
///     to the underlying <see cref="PlaybackSession" /> engagement state and events.
/// </summary>
internal sealed class PlayerEngagementController
{
    private readonly AsyncScope _async;
    private readonly Button _dislikeButton;
    private readonly Image _dislikeImage;
    private readonly Label _dislikesLabel;
    private readonly Button _likeButton;
    private readonly Image _likeImage;
    private readonly Label _likesLabel;
    private readonly PlaybackSession _session;

    public PlayerEngagementController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        PlaybackSession session,
        Button likeButton,
        Image likeImage,
        Label likesLabel,
        Button dislikeButton,
        Image dislikeImage,
        Label dislikesLabel)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _likeButton = likeButton;
        _likeImage = likeImage;
        _likesLabel = likesLabel;
        _dislikeButton = dislikeButton;
        _dislikeImage = dislikeImage;
        _dislikesLabel = dislikesLabel;

        _session.EngagementChanged += OnEngagementChanged;
        _session.RydEnabledChanged += OnRydEnabledChanged;
        _session.RatingStateChanged += OnRatingStateChanged;
        _session.VideoChanged += OnVideoChanged;
        _session.SessionEnded += OnSessionEnded;
        _session.Failed += OnSessionFailed;

        lifetime.OnRetire(() =>
        {
            _session.EngagementChanged -= OnEngagementChanged;
            _session.RydEnabledChanged -= OnRydEnabledChanged;
            _session.RatingStateChanged -= OnRatingStateChanged;
            _session.VideoChanged -= OnVideoChanged;
            _session.SessionEnded -= OnSessionEnded;
            _session.Failed -= OnSessionFailed;
            SetReactionSensitive(false);
        });

        UpdateUi();
    }

    private void OnEngagementChanged(VideoEngagement? engagement)
    {
        _async.Post(() => UpdateEngagementLabels(engagement));
    }

    private void OnRydEnabledChanged(bool _)
    {
        _async.Post(() => UpdateEngagementLabels(_session.Engagement));
    }

    private void OnRatingStateChanged(YouTubeRatingState ratingState)
    {
        _async.Post(() =>
        {
            SetRatingState(ratingState);
            SetReactionSensitive(_session.CanVote);
        });
    }

    private void OnVideoChanged(VideoSummary video, int playlistIndex)
    {
        _async.Post(() =>
        {
            UpdateEngagementLabels(null);
            SetRatingState(YouTubeRatingState.None);
            SetReactionSensitive(_session.CanVote);
        });
    }

    private void OnSessionEnded()
    {
        _async.Post(Clear);
    }

    private void OnSessionFailed(string detail)
    {
        _async.Post(Clear);
    }

    private void Clear()
    {
        UpdateEngagementLabels(null);
        SetRatingState(YouTubeRatingState.None);
        SetReactionSensitive(false);
    }

    private void UpdateUi()
    {
        SetReactionSensitive(_session.CanVote);
        SetRatingState(_session.RatingState);
        UpdateEngagementLabels(_session.Engagement);
    }

    private void UpdateEngagementLabels(VideoEngagement? engagement)
    {
        _likesLabel.SetVisible(true);
        _likesLabel.SetText(engagement?.Likes is { } likes ? PresentationFormatting.FormatCount(likes) : "—");

        var showDislikes = _session.RydEnabled;
        _dislikesLabel.SetVisible(showDislikes);
        if (!showDislikes) return;

        _dislikesLabel.SetText(
            engagement?.Dislikes is { } dislikes ? PresentationFormatting.FormatCount(dislikes) : "—");
    }

    private void SetReactionSensitive(bool sensitive)
    {
        _likeButton.SetSensitive(sensitive);
        _dislikeButton.SetSensitive(sensitive);
    }

    private void SetRatingState(YouTubeRatingState ratingState)
    {
        var isLiked = ratingState == YouTubeRatingState.Like;
        _likeImage.SetFromResource(isLiked
            ? "/giral/SilverScreen/Assets/liked-symbolic.svg"
            : "/giral/SilverScreen/Assets/like-symbolic.svg");
        if (isLiked)
            _likeButton.AddCssClass("accent");
        else
            _likeButton.RemoveCssClass("accent");

        _dislikeImage.SetFromResource(ratingState == YouTubeRatingState.Dislike
            ? "/giral/SilverScreen/Assets/disliked-symbolic.svg"
            : "/giral/SilverScreen/Assets/dislike-symbolic.svg");
    }
}