using SilverScreen.Core.Browsing.Posts;

namespace SilverScreen.Browsing.Posts;

public sealed record PostNavigationArgs(string PostId, YouTubePost? InitialPost = null);

public sealed record PostCardState(
    YouTubePost Post,
    bool IsMutatingVote = false,
    bool IsMutatingPoll = false,
    bool IsDetailView = false,
    bool IsOnAuthorChannel = false,
    bool IsCommentsOpen = false);

/// <summary>
///     Feature-scoped contract allowing <see cref="PostCardView" /> to trigger post interactions
///     identically inside channel feeds and the standalone post detail view.
/// </summary>
public interface IPostInteractionHandler
{
    Task ToggleLikeAsync(string postId);
    Task ToggleDislikeAsync(string postId);
    Task VotePollAsync(string postId, int choiceIndex);
    Task UnvotePollAsync(string postId);
    Task AnswerQuizAsync(string postId, int choiceIndex);
    void OpenComments(YouTubePost post);
    void OpenPost(YouTubePost post);
}

internal static class PostMutationsHelper
{
    public static YouTubePost ApplyOptimisticLike(YouTubePost post, bool targetLike)
    {
        var likeCount = post.LikeCount;
        if (likeCount is { } count && post.IsLiked != targetLike)
            likeCount = Math.Max(0, count + (targetLike ? 1 : -1));

        return post with
        {
            IsLiked = targetLike,
            IsDisliked = targetLike ? false : post.IsDisliked,
            LikeCount = likeCount
        };
    }

    public static YouTubePost ApplyOptimisticDislike(YouTubePost post, bool targetDislike)
    {
        var likeCount = post.LikeCount;
        if (targetDislike && post.IsLiked && likeCount is { } count)
            likeCount = Math.Max(0, count - 1);

        return post with
        {
            IsLiked = targetDislike ? false : post.IsLiked,
            IsDisliked = targetDislike,
            LikeCount = likeCount
        };
    }

    public static YouTubePost ApplyOptimisticPollVote(YouTubePost post, int? selectedChoiceIndex)
    {
        if (post.Attachment is not PollPostAttachment poll)
            return post;

        var updatedChoices = new YouTubePollChoice[poll.Choices.Count];
        for (var i = 0; i < poll.Choices.Count; i++)
        {
            var c = poll.Choices[i];
            var isSelected = selectedChoiceIndex == c.Index;
            updatedChoices[i] = c with { IsSelected = isSelected };
        }

        return post with
        {
            Attachment = poll with { Choices = [.. updatedChoices] }
        };
    }

    public static YouTubePost ApplyOptimisticQuizAnswer(YouTubePost post, int selectedChoiceIndex)
    {
        if (post.Attachment is not QuizPostAttachment quiz)
            return post;

        var updatedChoices = new YouTubeQuizChoice[quiz.Choices.Count];
        for (var i = 0; i < quiz.Choices.Count; i++)
        {
            var c = quiz.Choices[i];
            updatedChoices[i] = c with { IsSelected = c.Index == selectedChoiceIndex };
        }

        return post with
        {
            Attachment = quiz with { Choices = [.. updatedChoices] }
        };
    }
}
