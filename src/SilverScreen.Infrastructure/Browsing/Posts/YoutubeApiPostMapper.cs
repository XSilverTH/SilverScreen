using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Common;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Common;
using ApiImageAttachment = YoutubeAPI.Models.Posts.ImagePostAttachment;
using ApiMultiImageAttachment = YoutubeAPI.Models.Posts.MultiImagePostAttachment;
using ApiPlaylistAttachment = YoutubeAPI.Models.Posts.PlaylistPostAttachment;
using ApiPollAttachment = YoutubeAPI.Models.Posts.PollPostAttachment;
using ApiPost = YoutubeAPI.Models.Posts.Post;
using ApiPostAttachment = YoutubeAPI.Models.Posts.PostAttachment;
using ApiQuizAttachment = YoutubeAPI.Models.Posts.QuizPostAttachment;
using ApiSharedPostAttachment = YoutubeAPI.Models.Posts.SharedPostAttachment;
using ApiUnknownAttachment = YoutubeAPI.Models.Posts.UnknownPostAttachment;
using ApiVideoAttachment = YoutubeAPI.Models.Posts.VideoPostAttachment;

namespace SilverScreen.Infrastructure.Browsing.Posts;

internal static class YoutubeApiPostMapper
{
    private const int MaxSharedDepth = 3;

    public static YouTubePost Map(ApiPost post, int depth = 0)
    {
        var author = post.Author;
        var authorAvatarUrl = ThumbnailResolutionSelector.SelectAvatarThumbnail(author.Thumbnails);
        var authorUrl = author.Url.ToString();
        var textRuns = post.TextRuns.Count > 0
            ? new EquatableArray<YouTubePostTextRun>(
                post.TextRuns
                    .Select(static run => new YouTubePostTextRun(
                        run.Text,
                        run.Url?.ToString(),
                        run.ChannelId?.Value,
                        run.VideoId?.Value,
                        run.IsHashtag))
                    .ToArray())
            : EquatableArray<YouTubePostTextRun>.Empty;

        return new YouTubePost(
            post.Id.Value,
            string.IsNullOrWhiteSpace(author.Title) ? "Unknown" : author.Title,
            author.Id.Value,
            string.IsNullOrWhiteSpace(author.Handle) ? null : author.Handle,
            string.IsNullOrWhiteSpace(authorUrl) ? null : authorUrl,
            string.IsNullOrWhiteSpace(authorAvatarUrl) ? null : authorAvatarUrl,
            author.IsVerified,
            post.Url.ToString(),
            post.Text,
            post.PublishedText,
            post.PublishedAt,
            post.LikeCount,
            post.CommentCount,
            post.IsEdited,
            post.IsMembersOnly,
            MapAttachment(post.Attachment, depth),
            post.IsLiked,
            post.IsDisliked,
            post.CanLike,
            post.CanDislike,
            textRuns);
    }

    private static YouTubePostAttachment? MapAttachment(ApiPostAttachment? attachment, int depth)
    {
        return attachment switch
        {
            null => null,
            ApiImageAttachment image => MapImageAttachment(image.Images),
            ApiMultiImageAttachment multi => MapMultiImageAttachment(multi.Images),
            ApiPollAttachment poll => MapPollAttachment(poll),
            ApiQuizAttachment quiz => MapQuizAttachment(quiz),
            ApiVideoAttachment video => new VideoPostAttachment(YoutubeApiFeedHelpers.MapVideo(video.Video)),
            ApiPlaylistAttachment playlist => MapPlaylistAttachment(playlist),
            ApiSharedPostAttachment shared when depth < MaxSharedDepth =>
                new SharedPostAttachment(Map(shared.OriginalPost, depth + 1)),
            ApiSharedPostAttachment => new UnknownPostAttachment("sharedPostRenderer"),
            ApiUnknownAttachment unknown => new UnknownPostAttachment(unknown.RendererName),
            _ => new UnknownPostAttachment(attachment.GetType().Name)
        };
    }

    private static ImagePostAttachment? MapImageAttachment(IReadOnlyList<Thumbnail> images)
    {
        var mapped = MapImage(images);
        return mapped is null ? null : new ImagePostAttachment(mapped);
    }

    private static MultiImagePostAttachment? MapMultiImageAttachment(
        IReadOnlyList<IReadOnlyList<Thumbnail>> gallery)
    {
        if (gallery.Count == 0)
            return null;

        var items = new List<YouTubePostImage>(gallery.Count);
        foreach (var entry in gallery)
        {
            var mapped = MapImage(entry);
            if (mapped is not null)
                items.Add(mapped);
        }

        return items.Count == 0
            ? null
            : new MultiImagePostAttachment(new EquatableArray<YouTubePostImage>([.. items]));
    }

    private static YouTubePostImage? MapImage(IReadOnlyList<Thumbnail> thumbnails)
    {
        if (thumbnails.Count == 0)
            return null;

        var display = ThumbnailResolutionSelector.SelectPostDisplayImage(thumbnails);
        var largest = ThumbnailResolutionSelector.SelectLargestImage(thumbnails);
        if (display is null && largest is null)
            return null;

        var primary = display ?? largest!;
        var full = largest ?? display!;
        return new YouTubePostImage(
            primary.Url.ToString(),
            full.Url.ToString(),
            full.Width > 0 ? full.Width : primary.Width,
            full.Height > 0 ? full.Height : primary.Height);
    }

    private static PollPostAttachment MapPollAttachment(ApiPollAttachment poll)
    {
        var choices = new YouTubePollChoice[poll.Choices.Count];
        for (var i = 0; i < poll.Choices.Count; i++)
        {
            var c = poll.Choices[i];
            var imgUrl = c.Images.Count > 0
                ? ThumbnailResolutionSelector.SelectAvatarThumbnail(c.Images)
                  ?? ThumbnailResolutionSelector.SelectLargestImage(c.Images)?.Url.ToString()
                : null;
            choices[i] = new YouTubePollChoice(
                c.Index,
                c.Text,
                imgUrl,
                c.IsSelected,
                c.VoteRatio,
                c.VotePercentage,
                c.CanSelect,
                c.CanDeselect);
        }

        return new PollPostAttachment(
            poll.IsImagePoll,
            poll.TotalVotes,
            poll.TotalVotesText,
            new EquatableArray<YouTubePollChoice>(choices));
    }

    private static QuizPostAttachment MapQuizAttachment(ApiQuizAttachment quiz)
    {
        var choices = new YouTubeQuizChoice[quiz.Choices.Count];
        for (var i = 0; i < quiz.Choices.Count; i++)
        {
            var c = quiz.Choices[i];
            choices[i] = new YouTubeQuizChoice(
                c.Index,
                c.Text,
                c.IsCorrect,
                c.Explanation,
                c.IsSelected,
                c.VoteRatio,
                c.VotePercentage,
                c.CanSelect);
        }

        return new QuizPostAttachment(
            quiz.TotalVotes,
            quiz.TotalVotesText,
            new EquatableArray<YouTubeQuizChoice>(choices));
    }

    private static PlaylistPostAttachment MapPlaylistAttachment(ApiPlaylistAttachment attachment)
    {
        var playlist = attachment.Playlist;
        var thumb = ThumbnailResolutionSelector.SelectCardThumbnail(playlist.Thumbnails);
        return new PlaylistPostAttachment(
            playlist.Id.Value,
            playlist.Title,
            playlist.Url.ToString(),
            playlist.Author?.Title,
            playlist.Author?.Url.ToString(),
            string.IsNullOrWhiteSpace(thumb) ? null : thumb,
            playlist.ItemCount);
    }
}
