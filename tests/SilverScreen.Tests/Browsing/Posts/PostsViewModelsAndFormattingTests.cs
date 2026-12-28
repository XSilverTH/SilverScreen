using SilverScreen.Browsing.Channel;
using SilverScreen.Browsing.Posts;
using SilverScreen.Browsing.Search;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Browsing.Search;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Infrastructure.Account.Session;
using SilverScreen.Infrastructure.Browsing.Posts;
using SilverScreen.Player.RichText;
using YoutubeAPI.Models.Channels;
using YoutubeAPI.Models.Common;
using YoutubeAPI.Models.Playlists;
using YoutubeAPI.Models.Posts;
using YoutubeAPI.Models.ValueTypes;
using ApiImageAttachment = YoutubeAPI.Models.Posts.ImagePostAttachment;
using ApiMultiImageAttachment = YoutubeAPI.Models.Posts.MultiImagePostAttachment;
using ApiPlaylistAttachment = YoutubeAPI.Models.Posts.PlaylistPostAttachment;
using ApiPollAttachment = YoutubeAPI.Models.Posts.PollPostAttachment;
using ApiPost = YoutubeAPI.Models.Posts.Post;
using ApiQuizAttachment = YoutubeAPI.Models.Posts.QuizPostAttachment;
using ApiSharedPostAttachment = YoutubeAPI.Models.Posts.SharedPostAttachment;
using ApiUnknownAttachment = YoutubeAPI.Models.Posts.UnknownPostAttachment;
using ApiVideoAttachment = YoutubeAPI.Models.Posts.VideoPostAttachment;
using ApiVideoStats = YoutubeAPI.Models.Common.VideoStatistics;
using ApiVideoSummary = YoutubeAPI.Models.Videos.VideoSummary;
using ImagePostAttachment = SilverScreen.Core.Browsing.Posts.ImagePostAttachment;
using MultiImagePostAttachment = SilverScreen.Core.Browsing.Posts.MultiImagePostAttachment;
using PlaylistPostAttachment = SilverScreen.Core.Browsing.Posts.PlaylistPostAttachment;
using PollPostAttachment = SilverScreen.Core.Browsing.Posts.PollPostAttachment;
using QuizPostAttachment = SilverScreen.Core.Browsing.Posts.QuizPostAttachment;
using SharedPostAttachment = SilverScreen.Core.Browsing.Posts.SharedPostAttachment;
using UnknownPostAttachment = SilverScreen.Core.Browsing.Posts.UnknownPostAttachment;
using VideoPostAttachment = SilverScreen.Core.Browsing.Posts.VideoPostAttachment;

namespace SilverScreen.Tests.Browsing.Posts;

public sealed class PostsViewModelsAndFormattingTests
{
    private const string SamplePostId = "UgkxAbCdEfGhIjKlMnOpQrStUvWxYz012345";
    private const string SamplePostId2 = "UgkxZzYyXxWwVvUuTtSsRrQqPpOoNnMm9876";

    [Fact]
    public async Task ChannelPostsViewModel_LoadsPaginatesAndDeduplicates()
    {
        var post1 = CreatePost(SamplePostId, "First post");
        var post2 = CreatePost(SamplePostId2, "Second post");
        var service = new FakePostService
        {
            OnGetChannelPosts = (_, token) => token is null
                ? Task.FromResult(new YouTubePostsPage([post1], "tok-2"))
                : Task.FromResult(new YouTubePostsPage([post1, post2]))
        };
        var nav = new ShellNavigator();
        using var vm = new ChannelPostsViewModel(service, nav);

        await vm.EnsureLoadedAsync("https://www.youtube.com/@creator");
        Assert.Single(vm.State.Posts);
        Assert.True(vm.State.HasMore);
        Assert.Equal(SamplePostId, vm.State.Posts[0].Post.Id);

        // Second EnsureLoadedAsync for same URL is a no-op
        await vm.EnsureLoadedAsync("https://www.youtube.com/@creator");
        Assert.Equal(1, service.ChannelPostsCalls);

        await vm.LoadMoreAsync();
        Assert.Equal(2, vm.State.Posts.Count);
        Assert.False(vm.State.HasMore);
        Assert.Equal(SamplePostId2, vm.State.Posts[1].Post.Id);
    }

    [Fact]
    public async Task ChannelPostsViewModel_LikeToggleUpdatesOptimisticallyAndRollsBackOnError()
    {
        var post = CreatePost(SamplePostId, "Hello", 10);
        var session = CreateSignedInSession();
        var notifications = new CapturingNotificationService();
        var fail = false;
        var service = new FakePostService
        {
            OnGetChannelPosts = (_, _) => Task.FromResult(new YouTubePostsPage([post])),
            OnSetLike = (_, like) => fail
                ? Task.FromResult(new YouTubePostActionResult(false, ErrorMessage: "Network failed"))
                : Task.FromResult(new YouTubePostActionResult(true,
                    post with { IsLiked = like, LikeCount = like ? 11 : 10 }))
        };
        using var vm = new ChannelPostsViewModel(service, new ShellNavigator(), session, notifications);
        await vm.EnsureLoadedAsync("https://www.youtube.com/@creator");

        await vm.ToggleLikeAsync(SamplePostId);
        Assert.True(vm.State.Posts[0].Post.IsLiked);
        Assert.Equal(11, vm.State.Posts[0].Post.LikeCount);

        fail = true;
        await vm.ToggleLikeAsync(SamplePostId);
        Assert.True(vm.State.Posts[0].Post.IsLiked);
        Assert.Equal(11, vm.State.Posts[0].Post.LikeCount);
        Assert.Contains("Network failed", notifications.Messages);
    }

    [Fact]
    public async Task ChannelPostsViewModel_PollVoteAndUnvoteUpdateState()
    {
        var poll = new PollPostAttachment(
            false,
            100,
            "100 votes",
            [
                new YouTubePollChoice(0, "Option A", null, false, null, null, true),
                new YouTubePollChoice(1, "Option B", null, false, null, null, true)
            ]);
        var post = CreatePost(SamplePostId, "Vote!", attachment: poll);
        var votedPoll = new PollPostAttachment(
            false,
            101,
            "101 votes",
            [
                new YouTubePollChoice(0, "Option A", null, true, 0.72, "72%", CanDeselect: true),
                new YouTubePollChoice(1, "Option B", null, false, 0.28, "28%", true)
            ]);
        var votedPost = post with { Attachment = votedPoll };

        var service = new FakePostService
        {
            OnGetChannelPosts = (_, _) => Task.FromResult(new YouTubePostsPage([post])),
            OnVotePoll = (_, _) => Task.FromResult(new YouTubePostActionResult(true, votedPost)),
            OnUnvotePoll = _ => Task.FromResult(new YouTubePostActionResult(true, post))
        };
        using var vm = new ChannelPostsViewModel(service, new ShellNavigator(), CreateSignedInSession());
        await vm.EnsureLoadedAsync("https://www.youtube.com/@creator");

        await vm.VotePollAsync(SamplePostId, 0);
        var afterVote = Assert.IsType<PollPostAttachment>(vm.State.Posts[0].Post.Attachment);
        Assert.Equal(0, afterVote.SelectedChoice?.Index);
        Assert.Equal("72%", afterVote.Choices[0].VotePercentage);

        await vm.UnvotePollAsync(SamplePostId);
        var afterUnvote = Assert.IsType<PollPostAttachment>(vm.State.Posts[0].Post.Attachment);
        Assert.Null(afterUnvote.SelectedChoice);
    }

    [Fact]
    public async Task ChannelPostsViewModel_SignedOutInteractionShowsToastWithoutCallingService()
    {
        var post = CreatePost(SamplePostId, "Hello");
        var session = new InMemorySessionService();
        var notifications = new CapturingNotificationService();
        var likeCalled = false;
        var service = new FakePostService
        {
            OnGetChannelPosts = (_, _) => Task.FromResult(new YouTubePostsPage([post])),
            OnSetLike = (_, _) =>
            {
                likeCalled = true;
                return Task.FromResult(new YouTubePostActionResult(true));
            }
        };
        using var vm = new ChannelPostsViewModel(service, new ShellNavigator(), session, notifications);
        await vm.EnsureLoadedAsync("https://www.youtube.com/@creator");

        await vm.ToggleLikeAsync(SamplePostId);
        Assert.False(likeCalled);
        Assert.Contains("Sign in to like posts.", notifications.Messages);
    }

    [Fact]
    public async Task ChannelPostsViewModel_SyncsExternalPostUpdates()
    {
        var post = CreatePost(SamplePostId, "Hello", 5);
        var service = new FakePostService
        {
            OnGetChannelPosts = (_, _) => Task.FromResult(new YouTubePostsPage([post]))
        };
        using var vm = new ChannelPostsViewModel(service, new ShellNavigator());
        await vm.EnsureLoadedAsync("https://www.youtube.com/@creator");

        service.EmitPostUpdated(post with { IsLiked = true, LikeCount = 6 });

        Assert.True(vm.State.Posts[0].Post.IsLiked);
        Assert.Equal(6, vm.State.Posts[0].Post.LikeCount);
    }

    [Fact]
    public async Task ChannelPostsViewModel_OpenCommentsTogglesAndSwitchesSidebarInPlace()
    {
        var post1 = CreatePost(SamplePostId, "First");
        var post2 = CreatePost(SamplePostId2, "Second");
        var service = new FakePostService
        {
            OnGetChannelPosts = (_, _) => Task.FromResult(new YouTubePostsPage([post1, post2]))
        };
        using var nav = new ShellNavigator();
        using var vm = new ChannelPostsViewModel(service, nav);
        await vm.EnsureLoadedAsync("https://www.youtube.com/@creator");

        vm.OpenComments(post1);
        Assert.Equal(SamplePostId, vm.State.ActiveCommentsPostId);
        Assert.True(vm.State.Posts[0].IsCommentsOpen);
        Assert.False(vm.State.Posts[1].IsCommentsOpen);
        // Opening comments stays on the current page instead of pushing NavigationPage.Post
        Assert.NotEqual(NavigationPage.Post, nav.CurrentPage);

        vm.OpenComments(post2);
        Assert.Equal(SamplePostId2, vm.State.ActiveCommentsPostId);
        Assert.False(vm.State.Posts[0].IsCommentsOpen);
        Assert.True(vm.State.Posts[1].IsCommentsOpen);

        vm.OpenComments(post2);
        Assert.Null(vm.State.ActiveCommentsPostId);
        Assert.False(vm.State.Posts[1].IsCommentsOpen);
    }

    [Fact]
    public async Task PostDetailViewModel_LoadsInitialOrFetchesStandalonePost()
    {
        var fetched = CreatePost(SamplePostId, "Fetched post");
        var service = new FakePostService
        {
            OnGetPost = _ => Task.FromResult(new YouTubePostResult(fetched, true))
        };
        using var vm = new PostDetailViewModel(service, new ShellNavigator(), CreateSignedInSession());

        await vm.LoadAsync(SamplePostId);
        Assert.NotNull(vm.State.PostCard);
        Assert.True(vm.State.PostCard!.IsDetailView);
        Assert.Equal("Fetched post", vm.State.PostCard.Post.Text);
    }

    [Fact]
    public void YoutubeApiPostMapper_MapsAllAttachmentKinds()
    {
        var channelId = ChannelId.Parse("UC_x5XG1OV2P6uZZ5FSM9Ttw");
        var author = new ChannelSummary(
            channelId,
            "Creator",
            "@creator",
            new Uri($"https://www.youtube.com/channel/{channelId.Value}"),
            [new Thumbnail(new Uri("https://example.com/a.jpg"), 88, 88)],
            true,
            1000);
        var postId = PostId.Parse(SamplePostId);
        var thumb = new Thumbnail(new Uri("https://example.com/img.jpg"), 1024, 768);

        // Single image
        var imgPost = new ApiPost(postId, author, postId.ToUri(), "Img", "1d ago", null, 12, 3, false, false,
            new ApiImageAttachment([thumb]));
        var mappedImg = YoutubeApiPostMapper.Map(imgPost);
        var imgAtt = Assert.IsType<ImagePostAttachment>(mappedImg.Attachment);
        Assert.Equal("https://example.com/img.jpg", imgAtt.Image.Url);

        // Multi-image gallery
        var multiPost = imgPost with { Attachment = new ApiMultiImageAttachment([[thumb], [thumb]]) };
        var mappedMulti = YoutubeApiPostMapper.Map(multiPost);
        var multiAtt = Assert.IsType<MultiImagePostAttachment>(mappedMulti.Attachment);
        Assert.Equal(2, multiAtt.Images.Count);

        // Poll
        var pollPost = imgPost with
        {
            Attachment = new ApiPollAttachment(false, 42, "42 votes",
                [new PollChoice(0, "Yes", [], true, 0.8, "80%", true, true)])
        };
        var mappedPoll = YoutubeApiPostMapper.Map(pollPost);
        var pollAtt = Assert.IsType<PollPostAttachment>(mappedPoll.Attachment);
        Assert.Single(pollAtt.Choices);
        Assert.Equal("80%", pollAtt.Choices[0].VotePercentage);

        // Quiz
        var quizPost = imgPost with
        {
            Attachment = new ApiQuizAttachment(10, "10 votes",
                [new QuizChoice(0, "42", true, "Life, the universe, and everything.", true, 0.9, "90%")])
        };
        var mappedQuiz = YoutubeApiPostMapper.Map(quizPost);
        var quizAtt = Assert.IsType<QuizPostAttachment>(mappedQuiz.Attachment);
        Assert.Equal("Life, the universe, and everything.", quizAtt.Explanation);

        // Embedded video
        var videoId = VideoId.Parse("dQw4w9WgXcQ");
        var videoPost = imgPost with
        {
            Attachment = new ApiVideoAttachment(new ApiVideoSummary(
                videoId, "Title", author, TimeSpan.FromMinutes(3),
                new Uri($"https://www.youtube.com/watch?v={videoId.Value}"), [thumb],
                "1d ago", null, false, new ApiVideoStats(1000, null, null)))
        };
        var mappedVideo = YoutubeApiPostMapper.Map(videoPost);
        var videoAtt = Assert.IsType<VideoPostAttachment>(mappedVideo.Attachment);
        Assert.Equal("dQw4w9WgXcQ", videoAtt.Video.Id);

        // Embedded playlist
        var playlistId = PlaylistId.Parse("PL1234567890abcdef");
        var plPost = imgPost with
        {
            Attachment = new ApiPlaylistAttachment(new PlaylistSummary(
                playlistId, "My Playlist",
                new Uri($"https://www.youtube.com/playlist?list={playlistId.Value}"),
                author, 12, [thumb]))
        };
        var mappedPl = YoutubeApiPostMapper.Map(plPost);
        var plAtt = Assert.IsType<PlaylistPostAttachment>(mappedPl.Attachment);
        Assert.Equal(12, plAtt.VideoCount);

        // Shared post
        var sharedPost = imgPost with { Attachment = new ApiSharedPostAttachment(imgPost) };
        var mappedShared = YoutubeApiPostMapper.Map(sharedPost);
        var sharedAtt = Assert.IsType<SharedPostAttachment>(mappedShared.Attachment);
        Assert.Equal(SamplePostId, sharedAtt.OriginalPost.Id);

        // Unknown attachment
        var unkPost = imgPost with { Attachment = new ApiUnknownAttachment("futureRenderer") };
        var mappedUnk = YoutubeApiPostMapper.Map(unkPost);
        var unkAtt = Assert.IsType<UnknownPostAttachment>(mappedUnk.Attachment);
        Assert.Equal("futureRenderer", unkAtt.RendererName);
    }

    [Fact]
    public void PostFormatting_AndRichLabelMarkup_FormatCorrectly()
    {
        Assert.Equal(string.Empty, PostFormatting.FormatCompactCount(null));
        Assert.Equal(string.Empty, PostFormatting.FormatCompactCount(0));
        Assert.Equal("950", PostFormatting.FormatCompactCount(950));
        Assert.Equal("1.2K", PostFormatting.FormatCompactCount(1250));
        Assert.Equal("3.4M", PostFormatting.FormatCompactCount(3_450_000));

        var post = CreatePost(
            SamplePostId,
            "Check out #SilverScreen and https://example.com",
            textRuns:
            [
                new YouTubePostTextRun("Check out "),
                new YouTubePostTextRun("#SilverScreen", IsHashtag: true),
                new YouTubePostTextRun(" and "),
                new YouTubePostTextRun("example.com", "https://example.com")
            ]);

        var markup = PostFormatting.BuildBodyMarkup(post, false);
        Assert.Contains("href=\"hashtag:SilverScreen\"", markup);
        Assert.Contains("href=\"https://example.com\"", markup);
    }

    [Fact]
    public void ShellNavigator_NavigatesToPostAndChannelPostsTab()
    {
        using var navigator = new ShellNavigator();

        Assert.True(navigator.NavigateToChannel("https://www.youtube.com/@creator/posts", "Creator"));
        var channelArgs = Assert.IsType<ChannelNavigationArgs>(navigator.CurrentParameter);
        Assert.Equal(ChannelSection.Posts, channelArgs.InitialSection);

        Assert.True(navigator.NavigateToPost(SamplePostId));
        Assert.Equal(NavigationPage.Post, navigator.CurrentPage);
        Assert.True(navigator.ShowShellBackButton);
        Assert.True(navigator.GoBack());
        Assert.Equal(NavigationPage.Channel, navigator.CurrentPage);
    }

    [Fact]
    public async Task SearchViewModel_AndPlayerLinkRouter_RoutePostUrls()
    {
        string? openedPost = null;
        using var searchVm = new SearchViewModel(new NoOpSearchService(), new NoOpPlaybackService())
        {
            OpenPostRequested = postId =>
            {
                openedPost = postId;
                return Task.CompletedTask;
            }
        };

        var url = $"https://www.youtube.com/post/{SamplePostId}";
        Assert.True(SearchViewModel.IsPostTarget(url));
        var notice = await searchVm.SubmitAsync(url);
        Assert.Null(notice);
        Assert.Equal(SamplePostId, openedPost);

        string? routedPost = null;
        var router = new PlayerLinkRouter(
            static _ => { },
            static _ => { },
            static (_, _) => { },
            static _ => { },
            static _ => { },
            postId => routedPost = postId);

        Assert.True(router.Activate(url));
        Assert.Equal(SamplePostId, routedPost);
    }

    private static YouTubePost CreatePost(
        string id,
        string text,
        long? likeCount = 0,
        bool isLiked = false,
        YouTubePostAttachment? attachment = null,
        EquatableArray<YouTubePostTextRun> textRuns = default)
    {
        return new YouTubePost(
            id,
            "Creator",
            "UC_x5XG1OV2P6uZZ5FSM9Ttw",
            "@creator",
            "https://www.youtube.com/channel/UC_x5XG1OV2P6uZZ5FSM9Ttw",
            null,
            true,
            $"https://www.youtube.com/post/{id}",
            text,
            "2 days ago",
            DateTimeOffset.UtcNow.AddDays(-2),
            likeCount,
            5,
            false,
            false,
            attachment,
            isLiked,
            false,
            true,
            true,
            textRuns);
    }

    private static InMemorySessionService CreateSignedInSession()
    {
        var session = new InMemorySessionService();
        session.SetManualSession(
            "# Netscape HTTP Cookie File\n.youtube.com\tTRUE\t/\tTRUE\t2147483647\tSAPISID\ttesttoken\n",
            SessionCookieFormat.NetscapeCookiesText);
        return session;
    }

    private sealed class FakePostService : IPostService
    {
        public int ChannelPostsCalls { get; private set; }
        public Func<string, string?, Task<YouTubePostsPage>>? OnGetChannelPosts { get; init; }
        public Func<string, Task<YouTubePostResult>>? OnGetPost { get; init; }
        public Func<string, bool, Task<YouTubePostActionResult>>? OnSetLike { get; init; }
        public Func<string, bool, Task<YouTubePostActionResult>>? OnSetDislike { get; init; }
        public Func<string, int, Task<YouTubePostActionResult>>? OnVotePoll { get; init; }
        public Func<string, Task<YouTubePostActionResult>>? OnUnvotePoll { get; init; }
        public Func<string, int, Task<YouTubePostActionResult>>? OnAnswerQuiz { get; init; }

        public event EventHandler<YouTubePost>? PostUpdated;

        public Task<YouTubePostsPage> GetChannelPostsAsync(string channelUrl, string? continuationToken = null,
            CancellationToken cancellationToken = default)
        {
            ChannelPostsCalls++;
            return OnGetChannelPosts?.Invoke(channelUrl, continuationToken)
                   ?? Task.FromResult(YouTubePostsPage.Empty);
        }

        public Task<YouTubePostResult> GetPostAsync(string postIdOrUrl, CancellationToken cancellationToken = default)
        {
            return OnGetPost?.Invoke(postIdOrUrl)
                   ?? Task.FromResult(YouTubePostResult.Failed("Not found"));
        }

        public Task<YouTubePostActionResult> SetLikeAsync(string postId, bool like,
            CancellationToken cancellationToken = default)
        {
            return OnSetLike?.Invoke(postId, like)
                   ?? Task.FromResult(new YouTubePostActionResult(true));
        }

        public Task<YouTubePostActionResult> SetDislikeAsync(string postId, bool dislike,
            CancellationToken cancellationToken = default)
        {
            return OnSetDislike?.Invoke(postId, dislike)
                   ?? Task.FromResult(new YouTubePostActionResult(true));
        }

        public Task<YouTubePostActionResult> VotePollAsync(string postId, int choiceIndex,
            CancellationToken cancellationToken = default)
        {
            return OnVotePoll?.Invoke(postId, choiceIndex)
                   ?? Task.FromResult(new YouTubePostActionResult(true));
        }

        public Task<YouTubePostActionResult> UnvotePollAsync(string postId,
            CancellationToken cancellationToken = default)
        {
            return OnUnvotePoll?.Invoke(postId)
                   ?? Task.FromResult(new YouTubePostActionResult(true));
        }

        public Task<YouTubePostActionResult> AnswerQuizAsync(string postId, int choiceIndex,
            CancellationToken cancellationToken = default)
        {
            return OnAnswerQuiz?.Invoke(postId, choiceIndex)
                   ?? Task.FromResult(new YouTubePostActionResult(true));
        }

        public IYouTubeCommentService CreatePostCommentService()
        {
            return new NoOpCommentService();
        }

        public void EmitPostUpdated(YouTubePost post)
        {
            PostUpdated?.Invoke(this, post);
        }
    }

    private sealed class NoOpCommentService : IYouTubeCommentService
    {
        public Task<YouTubeCommentsResult> LoadFirstPageAsync(string videoId, YouTubeCommentSort sort, int count = 20,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new YouTubeCommentsResult([], true, "No comments."));
        }

        public Task<YouTubeCommentsResult> LoadNextPageAsync(int count = 20,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new YouTubeCommentsResult([], true, "No more comments."));
        }
    }

    private sealed class CapturingNotificationService : INotificationService
    {
        public List<string> Messages { get; } = [];

        public void ShowToast(string message)
        {
            Messages.Add(message);
        }
    }

    private sealed class NoOpSearchService : ISearchService
    {
        public Task<SearchResultPage> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new SearchResultPage([]));
        }
    }

    private sealed class NoOpPlaybackService : IPlaybackService
    {
        public Task<string> PlayAsync(PlaybackRequest request)
        {
            return Task.FromResult("Playing");
        }

        public Task<string> PlayAlternateAsync(PlaybackRequest request)
        {
            return Task.FromResult("Playing");
        }
    }
}