using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Preferences;
using SilverScreen.Player.Comments;
using SilverScreen.Player.RichText;

namespace SilverScreen.Browsing.Posts;

public sealed record PostNavigationArgs(string PostId, YouTubePost? InitialPost = null);

public sealed record PostCardState(
    YouTubePost Post,
    bool IsMutatingVote = false,
    bool IsMutatingPoll = false,
    bool IsDetailView = false,
    bool IsOnAuthorChannel = false,
    bool IsCommentsOpen = false);

/// <summary>Feature-scoped contract allowing <see cref="PostCardView" /> to trigger post interactions.</summary>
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

internal static class PostCommentsFeature
{
    private static readonly ILogger Logger = Log.ForContext(typeof(PostCommentsFeature));

    public static void RegisterPostCommentsAndLinks<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TVm>(
        IServiceCollection services,
        Func<TVm, Action<string>> externalLinkSelector)
        where TVm : class, IPostInteractionHandler
    {
        services.AddScoped<TVm>();
        services.AddScoped<IPostInteractionHandler>(static sp => sp.GetRequiredService<TVm>());
        services.AddScoped<IYouTubeCommentService>(static sp =>
            sp.GetRequiredService<IPostService>().CreatePostCommentService());
        services.AddScoped<CommentsViewModel>(static sp => new CommentsViewModel(
            sp.GetRequiredService<IYouTubeCommentService>(),
            sp.GetService<IPreferencesService>(),
            sp.GetService<INotificationService>()));
        services.AddScoped<PlayerLinkRouter>(sp =>
        {
            var vm = sp.GetRequiredService<TVm>();
            var nav = sp.GetRequiredService<INavigationService>();
            var playback = sp.GetRequiredService<IPlaybackModeRoutingService>();
            return new PlayerLinkRouter(
                static _ => { },
                video => playback.PlayAsync(new PlaybackRequest([video])).FireAndForget(Logger),
                (url, name) => nav.NavigateToChannel(url, name),
                tag => nav.NavigateToSearch("#" + tag),
                externalLinkSelector(vm),
                postId => nav.NavigateToPost(postId));
        });
    }
}

internal static class PostMutationsHelper
{
    private static YouTubePost ApplyOptimisticLike(YouTubePost post, bool targetLike)
    {
        var likeCount = post.LikeCount is { } count && post.IsLiked != targetLike
            ? Math.Max(0, count + (targetLike ? 1 : -1))
            : post.LikeCount;

        return post with
        {
            IsLiked = targetLike, IsDisliked = !targetLike && post.IsDisliked, LikeCount = likeCount
        };
    }

    private static YouTubePost ApplyOptimisticDislike(YouTubePost post, bool targetDislike)
    {
        var likeCount = targetDislike && post is { IsLiked: true, LikeCount: { } count }
            ? Math.Max(0, count - 1)
            : post.LikeCount;

        return post with
        {
            IsLiked = !targetDislike && post.IsLiked, IsDisliked = targetDislike, LikeCount = likeCount
        };
    }

    private static YouTubePost ApplyOptimisticPollVote(YouTubePost post, int? selectedChoiceIndex)
    {
        if (post.Attachment is not PollPostAttachment poll) return post;
        var updated = new YouTubePollChoice[poll.Choices.Count];
        for (var i = 0; i < poll.Choices.Count; i++)
            updated[i] = poll.Choices[i] with { IsSelected = selectedChoiceIndex == poll.Choices[i].Index };
        return post with { Attachment = poll with { Choices = [.. updated] } };
    }

    private static YouTubePost ApplyOptimisticQuizAnswer(YouTubePost post, int selectedChoiceIndex)
    {
        if (post.Attachment is not QuizPostAttachment quiz) return post;
        var updated = new YouTubeQuizChoice[quiz.Choices.Count];
        for (var i = 0; i < quiz.Choices.Count; i++)
            updated[i] = quiz.Choices[i] with { IsSelected = quiz.Choices[i].Index == selectedChoiceIndex };
        return post with { Attachment = quiz with { Choices = [.. updated] } };
    }

    public static Task RunLikeAsync(IPostService service,
        Func<string, bool, string, Func<YouTubePost, YouTubePost>,
            Func<string, YouTubePost, Task<YouTubePostActionResult>>, Task> exec, string postId)
    {
        return exec(postId, false, "Sign in to like posts.", static p => ApplyOptimisticLike(p, !p.IsLiked),
            (id, original) => service.SetLikeAsync(id, !original.IsLiked));
    }

    public static Task RunDislikeAsync(IPostService service,
        Func<string, bool, string, Func<YouTubePost, YouTubePost>,
            Func<string, YouTubePost, Task<YouTubePostActionResult>>, Task> exec, string postId)
    {
        return exec(postId, false, "Sign in to dislike posts.", static p => ApplyOptimisticDislike(p, !p.IsDisliked),
            (id, original) => service.SetDislikeAsync(id, !original.IsDisliked));
    }

    public static Task RunVotePollAsync(IPostService service,
        Func<string, bool, string, Func<YouTubePost, YouTubePost>,
            Func<string, YouTubePost, Task<YouTubePostActionResult>>, Task> exec, string postId, int idx)
    {
        return exec(postId, true, "Sign in to vote in polls.", p => ApplyOptimisticPollVote(p, idx),
            (id, _) => service.VotePollAsync(id, idx));
    }

    public static Task RunUnvotePollAsync(IPostService service,
        Func<string, bool, string, Func<YouTubePost, YouTubePost>,
            Func<string, YouTubePost, Task<YouTubePostActionResult>>, Task> exec, string postId)
    {
        return exec(postId, true, "Sign in to vote in polls.", static p => ApplyOptimisticPollVote(p, null),
            (id, _) => service.UnvotePollAsync(id));
    }

    public static Task RunAnswerQuizAsync(IPostService service,
        Func<string, bool, string, Func<YouTubePost, YouTubePost>,
            Func<string, YouTubePost, Task<YouTubePostActionResult>>, Task> exec, string postId, int idx)
    {
        return exec(postId, true, "Sign in to answer quizzes.", p => ApplyOptimisticQuizAnswer(p, idx),
            (id, _) => service.AnswerQuizAsync(id, idx));
    }
}