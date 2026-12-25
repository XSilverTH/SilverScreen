using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Preferences;
using SilverScreen.Player.Comments;

namespace SilverScreen.Tests.Player.Comments;

public sealed class CommentsViewModelTests
{
    [Fact]
    public async Task SuccessfulLoadProjectsTreeAndReplyExpansion()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var request = Assert.Single(service.Requests);
        var root = Comment("root");
        var reply = Comment("reply", "root");
        var nestedReply = Comment("nested", "reply");
        request.Completion.SetResult(new YouTubeCommentsResult([root, reply, nestedReply], true, "Comments loaded."));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.Equal(["root"], viewModel.State.VisibleComments.Select(row => row.Comment.Id));
        Assert.Equal(1, viewModel.State.VisibleComments[0].ReplyCount);
        Assert.False(viewModel.State.VisibleComments[0].RepliesExpanded);

        viewModel.ToggleReplies("root");
        Assert.Equal(["root", "reply"], viewModel.State.VisibleComments.Select(row => row.Comment.Id));
        Assert.True(viewModel.State.VisibleComments[0].RepliesExpanded);
        Assert.Equal(1, viewModel.State.VisibleComments[1].ReplyCount);

        viewModel.ToggleReplies("reply");
        Assert.Equal(["root", "reply", "nested"], viewModel.State.VisibleComments.Select(row => row.Comment.Id));
    }

    [Fact]
    public async Task ToggleCommentTextExpanded_TogglesAndResetsOnVideoChange()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var request = Assert.Single(service.Requests);
        request.Completion.SetResult(new YouTubeCommentsResult([Comment("c1")], true, "Comments loaded."));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.False(viewModel.State.VisibleComments[0].IsTextExpanded);

        viewModel.ToggleCommentTextExpanded("c1");
        Assert.True(viewModel.State.VisibleComments[0].IsTextExpanded);

        viewModel.ToggleCommentTextExpanded("c1");
        Assert.False(viewModel.State.VisibleComments[0].IsTextExpanded);

        viewModel.ToggleCommentTextExpanded("c1");
        Assert.True(viewModel.State.VisibleComments[0].IsTextExpanded);

        viewModel.SetVideo("bbbbbbbbbbb");
        var secondRequest = Assert.IsType<ControlledCommentService.Pending>(service.Requests[1]);
        secondRequest.Completion.SetResult(new YouTubeCommentsResult([Comment("c1")], true, "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.False(viewModel.State.VisibleComments[0].IsTextExpanded);
    }

    [Fact]
    public async Task SortSelectionCancelsPriorLoadAndInvokesSelectedSort()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var firstRequest = Assert.Single(service.Requests);
        Assert.Equal(YouTubeCommentSort.Top, firstRequest.Sort);

        viewModel.SetSortSelection(1);
        var secondRequest = Assert.IsType<ControlledCommentService.Pending>(service.Requests[1]);
        Assert.Equal(YouTubeCommentSort.Newest, secondRequest.Sort);
        Assert.True(firstRequest.Token.IsCancellationRequested);
        secondRequest.Completion.SetResult(new YouTubeCommentsResult([], true,
            "No comments were returned for this video."));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.Empty);
    }

    [Fact]
    public async Task StaleResultAfterVideoChangeIsIgnored()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var firstRequest = Assert.Single(service.Requests);

        viewModel.SetVideo("bbbbbbbbbbb");
        viewModel.EnsureLoaded();
        var secondRequest = Assert.IsType<ControlledCommentService.Pending>(service.Requests[1]);
        secondRequest.Completion.SetResult(new YouTubeCommentsResult([Comment("new")], true, "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        firstRequest.Completion.SetResult(new YouTubeCommentsResult([Comment("old")], true, "Comments loaded."));
        await Task.Delay(25);
        Assert.Equal(["new"], viewModel.State.VisibleComments.Select(row => row.Comment.Id));
    }

    [Fact]
    public async Task LoadMoreAsync_WhenHasMore_RequestsOnlyTheNextContinuationPage()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();

        var firstRequest = Assert.Single(service.Requests);
        Assert.Equal(CommentsViewModel.InitialPageSize, firstRequest.Count);
        Assert.True(firstRequest.IsFirstPage);
        var initialComments = Enumerable.Range(1, CommentsViewModel.InitialPageSize)
            .Select(i => Comment($"c_{i}"))
            .ToArray();
        firstRequest.Completion.SetResult(new YouTubeCommentsResult(initialComments, true, "Comments loaded.", true));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.True(viewModel.State.HasMore);
        Assert.False(viewModel.State.IsLoadingMore);
        Assert.Equal(CommentsViewModel.InitialPageSize, viewModel.State.VisibleComments.Count);

        var loadMoreTask = viewModel.LoadMoreAsync();
        await WaitForStateAsync(viewModel, state => state.IsLoadingMore);

        Assert.Equal(2, service.Requests.Count);
        var secondRequest = service.Requests[1];
        Assert.Equal(CommentsViewModel.PageSizeIncrement, secondRequest.Count);
        Assert.False(secondRequest.IsFirstPage);

        var expandedComments = Enumerable
            .Range(1, CommentsViewModel.InitialPageSize + CommentsViewModel.PageSizeIncrement)
            .Select(i => Comment($"c_{i}"))
            .ToArray();
        secondRequest.Completion.SetResult(new YouTubeCommentsResult(expandedComments, true, "Comments loaded."));

        await loadMoreTask;
        await WaitForStateAsync(viewModel, state => !state.IsLoadingMore);

        Assert.False(viewModel.State.HasMore);
        Assert.Equal(CommentsViewModel.InitialPageSize + CommentsViewModel.PageSizeIncrement,
            viewModel.State.VisibleComments.Count);
    }

    [Fact]
    public async Task SetVideo_AutomaticallyPreloadsCommentsWithoutRequiringEnsureLoaded()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);

        viewModel.SetVideo("aaaaaaaaaaa");

        var request = Assert.Single(service.Requests);
        Assert.Equal(YouTubeCommentSort.Top, request.Sort);
        Assert.Equal(CommentsViewModel.InitialPageSize, request.Count);
        Assert.Equal(CommentsViewStatus.Loading, viewModel.State.Status);

        var root = Comment("root");
        request.Completion.SetResult(new YouTubeCommentsResult([root], true, "Comments loaded."));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.Equal(["root"], viewModel.State.VisibleComments.Select(row => row.Comment.Id));

        // EnsureLoaded is a no-op when preloading has already completed
        viewModel.EnsureLoaded();
        Assert.Single(service.Requests);
    }

    [Fact]
    public void SetVideo_WithNullOrInvalidVideoId_DoesNotPreloadAndSetsUnavailable()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);

        viewModel.SetVideo(null);
        Assert.Empty(service.Requests);
        Assert.Equal(CommentsViewStatus.Unavailable, viewModel.State.Status);

        viewModel.SetVideo("invalid_short");
        Assert.Empty(service.Requests);
        Assert.Equal(CommentsViewStatus.Unavailable, viewModel.State.Status);
    }

    [Fact]
    public void SetVideo_TransitioningToNull_ClearsUnderlyingCommentService()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);

        viewModel.SetVideo("aaaaaaaaaaa");
        Assert.Single(service.Requests);
        Assert.Equal(0, service.ClearCallCount);

        viewModel.SetVideo(null);
        Assert.Equal(CommentsViewStatus.Unavailable, viewModel.State.Status);
        Assert.Equal(1, service.ClearCallCount);
    }

    [Fact]
    public void SetVideo_WithSameVideoId_DoesNotDuplicateRequest()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);

        viewModel.SetVideo("aaaaaaaaaaa");
        Assert.Single(service.Requests);

        viewModel.SetVideo("aaaaaaaaaaa");
        Assert.Single(service.Requests);
    }

    [Fact]
    public async Task Retry_AfterFailure_ReloadsCommentsForCurrentVideo()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);

        viewModel.SetVideo("aaaaaaaaaaa");
        Assert.Single(service.Requests);

        service.Requests[0].Completion.SetResult(new YouTubeCommentsResult([], false, "Network error"));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.Error);
        Assert.Equal(CommentsViewStatus.Error, viewModel.State.Status);

        viewModel.Retry();
        Assert.Equal(2, service.Requests.Count);

        service.Requests[1].Completion.SetResult(new YouTubeCommentsResult([Comment("c1")], true, ""));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.Equal(CommentsViewStatus.List, viewModel.State.Status);
    }

    [Fact]
    public async Task ToggleTranslationAsync_TranslatesAndTogglesBackToOriginalWithoutRefetching()
    {
        var service = new ControlledCommentService
        {
            TranslateHandler = (_, text, targetLanguage) =>
                Task.FromResult(new YouTubeCommentTranslationResult(true, $"[translated:{targetLanguage}] {text}"))
        };
        var prefs = new StubPreferencesService(new AppPreferences { YouTubeLanguage = "es" });
        using var viewModel = new CommentsViewModel(service, prefs);

        viewModel.SetVideo("dQw4w9WgXcQ");
        var request = Assert.Single(service.Requests);
        request.Completion.SetResult(new YouTubeCommentsResult(
            [
                new YouTubeComment("c1", "Author", "This is a great video and I love it", "1d ago", 5,
                    CanTranslate: true),
                new YouTubeComment("c2", "Author2", "Esta canción es muy buena", "1d ago", 2,
                    CanTranslate: false)
            ],
            true,
            "Loaded"));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.True(viewModel.State.VisibleComments[0].CanTranslate);
        Assert.False(viewModel.State.VisibleComments[0].IsTranslated);
        Assert.False(viewModel.State.VisibleComments[1].CanTranslate);

        await viewModel.ToggleTranslationAsync("c1");

        var translatedRow = viewModel.State.VisibleComments[0];
        Assert.True(translatedRow.IsTranslated);
        Assert.Equal("[translated:es] This is a great video and I love it", translatedRow.TranslatedText);
        Assert.Equal(1, service.TranslateCallCount);

        // Toggling again shows original without another service call
        await viewModel.ToggleTranslationAsync("c1");
        Assert.False(viewModel.State.VisibleComments[0].IsTranslated);
        Assert.Equal(1, service.TranslateCallCount);
    }

    [Fact]
    public async Task ToggleTranslationAsync_OnFailure_PublishesTranslationError()
    {
        var service = new ControlledCommentService
        {
            TranslateHandler = (_, _, _) =>
                Task.FromResult(
                    new YouTubeCommentTranslationResult(false, ErrorMessage: "Could not translate comment."))
        };
        using var viewModel = new CommentsViewModel(service);

        viewModel.SetVideo("dQw4w9WgXcQ");
        var request = Assert.Single(service.Requests);
        request.Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Author", "Hola amigos, gracias", "1d ago", 5, CanTranslate: true)],
            true,
            "Loaded"));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        await viewModel.ToggleTranslationAsync("c1");

        var row = viewModel.State.VisibleComments[0];
        Assert.False(row.IsTranslated);
        Assert.Equal("Could not translate comment.", row.TranslationError);
    }

    [Fact]
    public async Task ToggleReplies_WhenHasMoreRepliesAndNotYetLoaded_LoadsRepliesOnDemandAndProjectsTree()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");

        var initialRequest = Assert.Single(service.Requests);
        var root = new YouTubeComment("root", "RootAuthor", "Top comment", "1d ago", 10, null, 3,
            true);
        initialRequest.Completion.SetResult(new YouTubeCommentsResult([root], true, "Comments loaded."));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.Equal(3, viewModel.State.VisibleComments[0].ReplyCount);
        Assert.True(viewModel.State.VisibleComments[0].HasMoreReplies);
        Assert.False(viewModel.State.VisibleComments[0].RepliesExpanded);

        viewModel.ToggleReplies("root");
        var replyRequest = Assert.Single(service.ReplyRequests);
        Assert.Equal("root", replyRequest.ParentCommentId);
        Assert.True(viewModel.State.VisibleComments[0].IsLoadingReplies);
        Assert.True(viewModel.State.VisibleComments[0].RepliesExpanded);

        var updatedRoot = root with { HasMoreReplies = true };
        var reply1 = Comment("reply1", "root");
        var reply2 = Comment("reply2", "root");
        replyRequest.Completion.SetResult(new YouTubeCommentsResult([updatedRoot, reply1, reply2], true,
            "Replies loaded."));

        await WaitForStateAsync(viewModel, state =>
            state is { VisibleComments.Count: 3 } && !state.VisibleComments[0].IsLoadingReplies);

        Assert.Equal(["root", "reply1", "reply2"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));
        Assert.Equal(0, viewModel.State.VisibleComments[0].Depth);
        Assert.Equal(1, viewModel.State.VisibleComments[1].Depth);
        Assert.False(viewModel.State.VisibleComments[1].IsLastSibling);
        Assert.Null(viewModel.State.VisibleComments[1].LoadMoreRepliesParentId);
        Assert.Equal(1, viewModel.State.VisibleComments[2].Depth);
        Assert.True(viewModel.State.VisibleComments[2].IsLastSibling);
        Assert.Equal("root", viewModel.State.VisibleComments[2].LoadMoreRepliesParentId);

        var loadMoreTask = viewModel.LoadMoreRepliesAsync("root");
        Assert.Equal(2, service.ReplyRequests.Count);
        var secondReplyRequest = service.ReplyRequests[1];
        var finalRoot = updatedRoot with { HasMoreReplies = false };
        var reply3 = Comment("reply3", "root");
        secondReplyRequest.Completion.SetResult(new YouTubeCommentsResult([finalRoot, reply1, reply2, reply3], true,
            "Replies loaded."));
        await loadMoreTask;

        Assert.Equal(["root", "reply1", "reply2", "reply3"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));
        Assert.False(viewModel.State.VisibleComments[0].HasMoreReplies);
        Assert.Null(viewModel.State.VisibleComments[3].LoadMoreRepliesParentId);
    }

    [Fact]
    public async Task BuildVisibleComments_ProjectsAncestorLinesForMultiLevelTree()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");

        var request = Assert.Single(service.Requests);
        var root = Comment("root");
        var reply1 = Comment("reply1", "root");
        var reply2 = Comment("reply2", "root");
        var nested = Comment("nested", "reply1");
        request.Completion.SetResult(new YouTubeCommentsResult([root, reply1, reply2, nested], true,
            "Comments loaded."));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        viewModel.ToggleReplies("root");
        viewModel.ToggleReplies("reply1");

        Assert.Equal(["root", "reply1", "nested", "reply2"],
            viewModel.State.VisibleComments.Select(r => r.Comment.Id));

        var nestedRow = viewModel.State.VisibleComments[2];
        Assert.Equal(2, nestedRow.Depth);
        Assert.True(nestedRow.IsLastSibling);
        Assert.Equal([true], nestedRow.AncestorHasMoreSiblings);
        Assert.Equal(["root", "reply1"], nestedRow.AncestorCommentIds);
        Assert.Equal("reply1", nestedRow.ReplyToAuthorName);
    }

    [Fact]
    public async Task CollapseReplies_CollapsesTargetSubtreeWithoutAffectingAncestors()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");

        var request = Assert.Single(service.Requests);
        var root = Comment("root");
        var reply1 = Comment("reply1", "root");
        var nested = Comment("nested", "reply1");
        request.Completion.SetResult(new YouTubeCommentsResult([root, reply1, nested], true, "Comments loaded."));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        viewModel.ToggleReplies("root");
        viewModel.ToggleReplies("reply1");
        Assert.Equal(["root", "reply1", "nested"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));

        viewModel.CollapseReplies("reply1");
        Assert.Equal(["root", "reply1"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));
        Assert.True(viewModel.State.VisibleComments[0].RepliesExpanded);
        Assert.False(viewModel.State.VisibleComments[1].RepliesExpanded);

        viewModel.CollapseReplies("root");
        Assert.Equal(["root"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));
        Assert.False(viewModel.State.VisibleComments[0].RepliesExpanded);
    }

    [Fact]
    public async Task LoadMoreReplies_ComputesRemainingReplyCountAcrossBatches()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");

        var root = new YouTubeComment("root", "Root", "Top", "1d ago", 10, null, 95, true);
        Assert.Single(service.Requests).Completion.SetResult(new YouTubeCommentsResult([root], true, "Loaded"));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        viewModel.ToggleReplies("root");
        var firstBatch = Enumerable.Range(1, 20).Select(i => Comment($"r{i}", "root")).ToList();
        Assert.Single(service.ReplyRequests).Completion.SetResult(
            new YouTubeCommentsResult([root, .. firstBatch], true, "Replies loaded."));

        await WaitForStateAsync(viewModel, state => state.VisibleComments.Count == 21);
        var lastFirstBatch = viewModel.State.VisibleComments[^1];
        Assert.Equal("root", lastFirstBatch.LoadMoreRepliesParentId);
        Assert.Equal(75, lastFirstBatch.LoadMoreRepliesRemainingCount);

        var secondLoad = viewModel.LoadMoreRepliesAsync("root");
        var secondBatch = Enumerable.Range(21, 20).Select(i => Comment($"r{i}", "root")).ToList();
        service.ReplyRequests[1].Completion.SetResult(
            new YouTubeCommentsResult([root, .. firstBatch, .. secondBatch], true, "Replies loaded."));
        await secondLoad;

        Assert.Equal(41, viewModel.State.VisibleComments.Count);
        Assert.Equal(55, viewModel.State.VisibleComments[^1].LoadMoreRepliesRemainingCount);
    }

    [Fact]
    public async Task ToggleReplies_WhenInitialReplyLoadFails_ResetsExpandedStateForRetry()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");

        var root = new YouTubeComment("root", "Root", "Top", "1d ago", 10, null, 5, true);
        Assert.Single(service.Requests).Completion.SetResult(new YouTubeCommentsResult([root], true, "Loaded"));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        viewModel.ToggleReplies("root");
        Assert.Single(service.ReplyRequests).Completion.SetResult(
            new YouTubeCommentsResult([], false, "Could not load replies."));

        await WaitForStateAsync(viewModel, state => !state.VisibleComments[0].IsLoadingReplies);
        Assert.False(viewModel.State.VisibleComments[0].RepliesExpanded);
    }

    [Fact]
    public async Task FlatRepliesWithLeadingMentions_ReconstructNestedReplyThreads()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");

        var root = new YouTubeComment("root", "@Sizukun1", "Top comment", "3y ago", 1200, null, 10, true);
        Assert.Single(service.Requests).Completion.SetResult(new YouTubeCommentsResult([root], true, "Loaded"));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        viewModel.ToggleReplies("root");
        var flatReplies = new[]
        {
            new YouTubeComment("r1", "@kolvis6626", "opportunity", "3y ago", 127, "root"),
            new YouTubeComment("r2", "@triadwarfare", "OP may complain", "3y ago", 1, "root"),
            new YouTubeComment("r3", "@GCY-q9b", "\u200b\u00a0@triadwarfare\u00a0of course", "3y ago", 57, "root"),
            new YouTubeComment("r4", "@greeber18", "@kolvis6626 business motto", "3y ago", 8, "root"),
            new YouTubeComment("r5", "@Muhluri", "@triadwarfare yeah thats fine", "3y ago", 0, "root"),
            new YouTubeComment("r6", "@krise99391", "overestimated meme items", "3y ago", 5, "root"),
            new YouTubeComment("r7", "@Bakashi", "@GCY-q9b They would definitely", "3y ago", 6, "root")
        };
        Assert.Single(service.ReplyRequests).Completion.SetResult(
            new YouTubeCommentsResult([root, .. flatReplies], true, "Replies loaded."));

        await WaitForStateAsync(viewModel, state => state.VisibleComments.Count == 8);

        Assert.Equal(["root", "r1", "r4", "r2", "r3", "r7", "r5", "r6"],
            viewModel.State.VisibleComments.Select(r => r.Comment.Id));
        Assert.Equal([0, 1, 2, 1, 2, 3, 2, 1],
            viewModel.State.VisibleComments.Select(r => r.Depth));

        var bakashi = viewModel.State.VisibleComments[5];
        Assert.Equal(["root", "r2", "r3"], bakashi.AncestorCommentIds);
        Assert.Equal("@GCY-q9b", bakashi.ReplyToAuthorName);

        // Remaining count accounts for all 7 loaded replies across all depths (10 - 7 = 3)
        var lastVisible = viewModel.State.VisibleComments[^1];
        Assert.Equal("root", lastVisible.LoadMoreRepliesParentId);
        Assert.Equal(3, lastVisible.LoadMoreRepliesRemainingCount);

        // Collapsing @triadwarfare hides r3, r7, r5 and keeps its direct reply count (2)
        viewModel.CollapseReplies("r2");
        Assert.Equal(["root", "r1", "r4", "r2", "r6"],
            viewModel.State.VisibleComments.Select(r => r.Comment.Id));
        Assert.Equal(2, viewModel.State.VisibleComments[3].ReplyCount);
    }

    [Fact]
    public async Task BeginCollapseReplies_MarksOnlyTargetDescendantsCollapsingThenRemovesThem()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");

        var root = Comment("root");
        var reply1 = Comment("reply1", "root");
        var nested = Comment("nested", "reply1");
        var reply2 = Comment("reply2", "root");
        Assert.Single(service.Requests).Completion.SetResult(
            new YouTubeCommentsResult([root, reply1, nested, reply2], true, "Loaded"));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        viewModel.ToggleReplies("root");
        viewModel.ToggleReplies("reply1");
        Assert.Equal(["root", "reply1", "nested", "reply2"],
            viewModel.State.VisibleComments.Select(r => r.Comment.Id));

        // Child collapse marks only nested as IsCollapsing, then removes it
        viewModel.BeginCollapseReplies("reply1", animationDurationMs: 25);
        Assert.Equal([false, false, true, false],
            viewModel.State.VisibleComments.Select(r => r.IsCollapsing));

        await WaitForStateAsync(viewModel, state => state.VisibleComments.Count == 3);
        Assert.Equal(["root", "reply1", "reply2"],
            viewModel.State.VisibleComments.Select(r => r.Comment.Id));

        // Parent collapse marks reply1 and reply2 as IsCollapsing, then removes them
        viewModel.BeginCollapseReplies("root", animationDurationMs: 25);
        Assert.Equal([false, true, true],
            viewModel.State.VisibleComments.Select(r => r.IsCollapsing));

        await WaitForStateAsync(viewModel, state => state.VisibleComments.Count == 1);
        Assert.Equal(["root"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));
    }

    private static YouTubeComment Comment(string id, string? parentId = null)
    {
        return new YouTubeComment(id, id, id, "", 0, parentId);
    }

    private static async Task WaitForStateAsync(CommentsViewModel viewModel,
        Func<CommentsViewState, bool> predicate)
    {
        if (predicate(viewModel.State))
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        viewModel.StateChanged += OnStateChanged;
        try
        {
            if (!predicate(viewModel.State))
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            viewModel.StateChanged -= OnStateChanged;
        }

        return;

        void OnStateChanged(object? sender, CommentsViewState state)
        {
            if (predicate(state))
                completion.TrySetResult();
        }
    }

    [Fact]
    public async Task ToggleLikeAsync_LikesAndUnlikesCommentOptimistically()
    {
        var service = new ControlledCommentService { SetCommentLikeResult = true };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var firstRequest = Assert.Single(service.Requests);
        firstRequest.Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Author", "Nice!", "1h ago", 5, CanLike: true)],
            true,
            "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        await viewModel.ToggleLikeAsync("c1");

        var likedRow = Assert.Single(viewModel.State.VisibleComments);
        Assert.True(likedRow.Comment.IsLiked);
        Assert.Equal(6, likedRow.Comment.LikeCount);
        Assert.Equal(("c1", true), Assert.Single(service.LikeCalls));

        await viewModel.ToggleLikeAsync("c1");

        var unlikedRow = Assert.Single(viewModel.State.VisibleComments);
        Assert.False(unlikedRow.Comment.IsLiked);
        Assert.Equal(5, unlikedRow.Comment.LikeCount);
        Assert.Equal(("c1", false), service.LikeCalls[^1]);
    }

    [Fact]
    public async Task ToggleLikeAsync_RevertsStateWhenServiceFails()
    {
        var service = new ControlledCommentService { SetCommentLikeResult = false };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var firstRequest = Assert.Single(service.Requests);
        firstRequest.Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Author", "Nice!", "1h ago", 5, CanLike: true)],
            true,
            "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        await viewModel.ToggleLikeAsync("c1");

        var row = Assert.Single(viewModel.State.VisibleComments);
        Assert.False(row.Comment.IsLiked);
        Assert.Equal(5, row.Comment.LikeCount);
    }

    [Fact]
    public async Task PostCommentAsync_PostsCommentAndTransitionsEmptyToList()
    {
        var tcs = new TaskCompletionSource<YouTubeCommentPostResult>(TaskCreationOptions
            .RunContinuationsAsynchronously);
        var service = new ControlledCommentService
        {
            PostCommentHandler = (_, _) => tcs.Task
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var firstRequest = Assert.Single(service.Requests);
        firstRequest.Completion.SetResult(new YouTubeCommentsResult([], true,
            "No comments were returned for this video."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.Empty);

        var postTask = viewModel.PostCommentAsync("  Hello world!  ", "Alice", "https://example.com/a.png");
        await WaitForStateAsync(viewModel, state => state.IsPostingComment);

        tcs.SetResult(new YouTubeCommentPostResult(
            true,
            new YouTubeComment("posted-1", "YouTube user", "Hello world!", "0 seconds ago", 0)));

        var succeeded = await postTask;
        Assert.True(succeeded);
        Assert.False(viewModel.State.IsPostingComment);
        Assert.Null(viewModel.State.PostCommentError);
        Assert.Equal(CommentsViewStatus.List, viewModel.State.Status);
        var row = Assert.Single(viewModel.State.VisibleComments);
        Assert.Equal("posted-1", row.Comment.Id);
        Assert.Equal("Alice", row.Comment.AuthorName);
        Assert.Equal("https://example.com/a.png", row.Comment.AuthorAvatarUrl);
        Assert.Equal("Hello world!", row.Comment.Text);
        Assert.Equal(("aaaaaaaaaaa", "Hello world!"), Assert.Single(service.PostCalls));
    }

    [Fact]
    public async Task PostCommentAsync_SetsErrorAndKeepsListUnchangedWhenServiceFails()
    {
        var service = new ControlledCommentService
        {
            PostCommentHandler = (_, _) => Task.FromResult(
                new YouTubeCommentPostResult(false, ErrorMessage: "Sign in to YouTube to post a comment."))
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        var firstRequest = Assert.Single(service.Requests);
        firstRequest.Completion.SetResult(new YouTubeCommentsResult([Comment("c1")], true, "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        var succeeded = await viewModel.PostCommentAsync("Test comment");

        Assert.False(succeeded);
        Assert.False(viewModel.State.IsPostingComment);
        Assert.Equal("Sign in to YouTube to post a comment.", viewModel.State.PostCommentError);
        Assert.Equal(["c1"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));

        viewModel.ClearPostError();
        Assert.Null(viewModel.State.PostCommentError);
    }

    [Fact]
    public async Task PostCommentAsync_IgnoresStaleResultAfterVideoChange()
    {
        var tcs = new TaskCompletionSource<YouTubeCommentPostResult>(TaskCreationOptions
            .RunContinuationsAsynchronously);
        var service = new ControlledCommentService
        {
            PostCommentHandler = (_, _) => tcs.Task
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        service.Requests[0].Completion.SetResult(new YouTubeCommentsResult([Comment("c1")], true, "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        var postTask = viewModel.PostCommentAsync("Old video comment");
        await WaitForStateAsync(viewModel, state => state.IsPostingComment);

        viewModel.SetVideo("bbbbbbbbbbb");
        viewModel.EnsureLoaded();
        service.Requests[1].Completion.SetResult(new YouTubeCommentsResult([Comment("c2")], true, "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        tcs.SetResult(new YouTubeCommentPostResult(true, Comment("stale-posted")));
        var succeeded = await postTask;

        Assert.False(succeeded);
        Assert.Equal(["c2"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));
    }

    [Fact]
    public async Task SaveEditAsync_UpdatesCommentTextAndExitsEditMode()
    {
        var service = new ControlledCommentService
        {
            UpdateCommentHandler = (id, text) => Task.FromResult(new YouTubeCommentPostResult(
                true,
                new YouTubeComment(id, "Alice", text, "1m ago", 2, CanEdit: true, CanDelete: true, IsEdited: true)))
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        service.Requests[0].Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Alice", "Original", "1m ago", 2, CanEdit: true, CanDelete: true)],
            true,
            "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        var initialRow = Assert.Single(viewModel.State.VisibleComments);
        Assert.True(initialRow.CanEdit);
        Assert.True(initialRow.CanDelete);
        Assert.False(initialRow.IsEditing);

        viewModel.BeginEdit("c1");
        Assert.True(Assert.Single(viewModel.State.VisibleComments).IsEditing);

        var saved = await viewModel.SaveEditAsync("c1", "  Edited text  ");
        Assert.True(saved);

        var updatedRow = Assert.Single(viewModel.State.VisibleComments);
        Assert.False(updatedRow.IsEditing);
        Assert.False(updatedRow.IsSavingEdit);
        Assert.Null(updatedRow.EditError);
        Assert.Equal("Edited text", updatedRow.Comment.Text);
        Assert.True(updatedRow.Comment.IsEdited);
        Assert.Equal(("c1", "Edited text"), Assert.Single(service.UpdateCalls));
    }

    [Fact]
    public async Task SaveEditAsync_SetsErrorAndRemainsInEditModeWhenServiceFails()
    {
        var service = new ControlledCommentService
        {
            UpdateCommentHandler = (_, _) => Task.FromResult(
                new YouTubeCommentPostResult(false, ErrorMessage: "Could not update comment."))
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        service.Requests[0].Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Alice", "Original", "1m ago", 0, CanEdit: true)],
            true,
            "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        viewModel.BeginEdit("c1");
        var saved = await viewModel.SaveEditAsync("c1", "Updated");

        Assert.False(saved);
        var row = Assert.Single(viewModel.State.VisibleComments);
        Assert.True(row.IsEditing);
        Assert.Equal("Could not update comment.", row.EditError);
        Assert.Equal("Original", row.Comment.Text);

        viewModel.CancelEdit("c1");
        row = Assert.Single(viewModel.State.VisibleComments);
        Assert.False(row.IsEditing);
        Assert.Null(row.EditError);
    }

    [Fact]
    public async Task DeleteCommentAsync_RemovesCommentAndTransitionsToEmptyWhenLastTopLevel()
    {
        var service = new ControlledCommentService
        {
            DeleteCommentHandler = _ => Task.FromResult(new YouTubeCommentActionResult(true))
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        service.Requests[0].Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Alice", "Mine", "1m ago", 0, CanDelete: true)],
            true,
            "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        var deleted = await viewModel.DeleteCommentAsync("c1");

        Assert.True(deleted);
        Assert.Equal(CommentsViewStatus.Empty, viewModel.State.Status);
        Assert.Empty(viewModel.State.VisibleComments);
        Assert.Equal("c1", Assert.Single(service.DeleteCalls));
    }

    [Fact]
    public async Task DeleteCommentAsync_SetsErrorAndKeepsCommentWhenServiceFails()
    {
        var service = new ControlledCommentService
        {
            DeleteCommentHandler = _ => Task.FromResult(
                new YouTubeCommentActionResult(false, "Could not delete comment."))
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        viewModel.EnsureLoaded();
        service.Requests[0].Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Alice", "Mine", "1m ago", 0, CanDelete: true)],
            true,
            "Comments loaded."));
        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);

        var deleted = await viewModel.DeleteCommentAsync("c1");

        Assert.False(deleted);
        Assert.Equal(CommentsViewStatus.List, viewModel.State.Status);
        var row = Assert.Single(viewModel.State.VisibleComments);
        Assert.False(row.IsDeleting);
        Assert.Equal("Could not delete comment.", row.DeleteError);
    }

    [Fact]
    public async Task PostReplyAsync_OnTopLevelComment_InsertsReplyExpandsParentAndUpdatesReplyCount()
    {
        var service = new ControlledCommentService
        {
            PostReplyHandler = (parentId, text) =>
                Task.FromResult(new YouTubeCommentPostResult(
                    true,
                    new YouTubeComment("reply-1", "Alice", text, "Just now", 0, parentId)))
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        var request = Assert.Single(service.Requests);
        request.Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Bob", "Parent comment", "1h ago", 2, CanReply: true)],
            true,
            "Loaded"));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        Assert.True(viewModel.State.VisibleComments[0].CanReply);

        viewModel.BeginReply("c1");
        Assert.True(viewModel.State.VisibleComments[0].IsReplying);

        var posted = await viewModel.PostReplyAsync("c1", "  Hello Bob!  ", "Alice");
        Assert.True(posted);
        Assert.Single(service.ReplyPostCalls);
        Assert.Equal(("c1", "Hello Bob!"), service.ReplyPostCalls[0]);

        Assert.Equal(["c1", "reply-1"], viewModel.State.VisibleComments.Select(r => r.Comment.Id));
        Assert.False(viewModel.State.VisibleComments[0].IsReplying);
        Assert.True(viewModel.State.VisibleComments[0].RepliesExpanded);
        Assert.Equal(1, viewModel.State.VisibleComments[0].ReplyCount);
        Assert.Equal("Hello Bob!", viewModel.State.VisibleComments[1].Comment.Text);
    }

    [Fact]
    public async Task BeginReply_OnNestedReply_PrefillsAuthorMentionAndPreservesDraft()
    {
        var service = new ControlledCommentService();
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        var request = Assert.Single(service.Requests);
        request.Completion.SetResult(new YouTubeCommentsResult(
            [
                new YouTubeComment("c1", "Bob", "Parent", "1h ago", 0, ReplyCount: 1, CanReply: true),
                new YouTubeComment("r1", "@Alice", "First reply", "30m ago", 0, "c1", CanReply: true)
            ],
            true,
            "Loaded"));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        viewModel.ToggleReplies("c1");
        viewModel.BeginReply("r1");

        var replyRow = viewModel.State.VisibleComments[1];
        Assert.True(replyRow.IsReplying);
        Assert.Equal("@Alice ", replyRow.ReplyDraft);

        viewModel.UpdateReplyDraft("r1", "@Alice custom draft");
        viewModel.ToggleReplies("c1");
        viewModel.ToggleReplies("c1");
        Assert.Equal("@Alice custom draft", viewModel.State.VisibleComments[1].ReplyDraft);

        viewModel.CancelReply("r1");
        Assert.False(viewModel.State.VisibleComments[1].IsReplying);
        Assert.Null(viewModel.State.VisibleComments[1].ReplyDraft);
    }

    [Fact]
    public async Task PostReplyAsync_WhenServiceFails_SetsReplyErrorAndKeepsDraft()
    {
        var service = new ControlledCommentService
        {
            PostReplyHandler = (_, _) =>
                Task.FromResult(new YouTubeCommentPostResult(false, ErrorMessage: "Rate limited"))
        };
        using var viewModel = new CommentsViewModel(service);
        viewModel.SetVideo("aaaaaaaaaaa");
        var request = Assert.Single(service.Requests);
        request.Completion.SetResult(new YouTubeCommentsResult(
            [new YouTubeComment("c1", "Bob", "Parent", "1h ago", 0, CanReply: true)],
            true,
            "Loaded"));

        await WaitForStateAsync(viewModel, state => state.Status == CommentsViewStatus.List);
        viewModel.BeginReply("c1");
        var posted = await viewModel.PostReplyAsync("c1", "My reply");

        Assert.False(posted);
        var row = Assert.Single(viewModel.State.VisibleComments);
        Assert.True(row.IsReplying);
        Assert.False(row.IsPostingReply);
        Assert.Equal("My reply", row.ReplyDraft);
        Assert.Equal("Rate limited", row.ReplyError);
    }

    private sealed class ControlledCommentService : IYouTubeCommentService
    {
        public bool SetCommentLikeResult { get; init; } = true;
        public List<(string CommentId, bool Like)> LikeCalls { get; } = [];
        public List<(string VideoId, string Text)> PostCalls { get; } = [];
        public List<(string ParentCommentId, string Text)> ReplyPostCalls { get; } = [];
        public List<(string CommentId, string Text)> UpdateCalls { get; } = [];
        public List<string> DeleteCalls { get; } = [];
        public Func<string, string, Task<YouTubeCommentPostResult>>? PostCommentHandler { get; init; }
        public Func<string, string, Task<YouTubeCommentPostResult>>? PostReplyHandler { get; init; }
        public Func<string, string, Task<YouTubeCommentPostResult>>? UpdateCommentHandler { get; init; }
        public Func<string, Task<YouTubeCommentActionResult>>? DeleteCommentHandler { get; init; }

        public List<Pending> Requests { get; } = [];
        public List<PendingReplies> ReplyRequests { get; } = [];
        public int TranslateCallCount { get; private set; }
        public Func<string, string, string?, Task<YouTubeCommentTranslationResult>>? TranslateHandler { get; init; }

        public int ClearCallCount { get; private set; }

        public Task<bool> SetCommentLikeAsync(
            string commentId,
            bool like,
            CancellationToken cancellationToken = default)
        {
            LikeCalls.Add((commentId, like));
            return Task.FromResult(SetCommentLikeResult);
        }

        public Task<YouTubeCommentPostResult> PostCommentAsync(
            string videoId,
            string text,
            CancellationToken cancellationToken = default)
        {
            PostCalls.Add((videoId, text));
            return PostCommentHandler is not null
                ? PostCommentHandler(videoId, text)
                : Task.FromResult(new YouTubeCommentPostResult(false, ErrorMessage: "Not configured"));
        }

        public Task<YouTubeCommentPostResult> PostReplyAsync(
            string parentCommentId,
            string text,
            CancellationToken cancellationToken = default)
        {
            ReplyPostCalls.Add((parentCommentId, text));
            return PostReplyHandler is not null
                ? PostReplyHandler(parentCommentId, text)
                : Task.FromResult(new YouTubeCommentPostResult(false, ErrorMessage: "Not configured"));
        }

        public Task<YouTubeCommentPostResult> UpdateCommentAsync(
            string commentId,
            string text,
            CancellationToken cancellationToken = default)
        {
            UpdateCalls.Add((commentId, text));
            return UpdateCommentHandler is not null
                ? UpdateCommentHandler(commentId, text)
                : Task.FromResult(new YouTubeCommentPostResult(false, ErrorMessage: "Not configured"));
        }

        public Task<YouTubeCommentActionResult> DeleteCommentAsync(
            string commentId,
            CancellationToken cancellationToken = default)
        {
            DeleteCalls.Add(commentId);
            return DeleteCommentHandler is not null
                ? DeleteCommentHandler(commentId)
                : Task.FromResult(new YouTubeCommentActionResult(false, "Not configured"));
        }

        public Task<YouTubeCommentsResult> LoadFirstPageAsync(
            string videoId,
            YouTubeCommentSort sort,
            int count = 20,
            CancellationToken cancellationToken = default)
        {
            var pending = new Pending(sort, count, true, cancellationToken);
            Requests.Add(pending);
            return pending.Completion.Task;
        }

        public Task<YouTubeCommentsResult> LoadNextPageAsync(
            int count = 20,
            CancellationToken cancellationToken = default)
        {
            var pending = new Pending(YouTubeCommentSort.Top, count, false, cancellationToken);
            Requests.Add(pending);
            return pending.Completion.Task;
        }

        public Task<YouTubeCommentsResult> LoadRepliesAsync(
            string parentCommentId,
            CancellationToken cancellationToken = default)
        {
            var pending = new PendingReplies(parentCommentId);
            ReplyRequests.Add(pending);
            return pending.Completion.Task;
        }

        public void Clear()
        {
            ClearCallCount++;
        }

        public Task<YouTubeCommentTranslationResult> TranslateCommentAsync(
            string commentId,
            string text,
            string? targetLanguage = null,
            CancellationToken cancellationToken = default)
        {
            TranslateCallCount++;
            return TranslateHandler is not null
                ? TranslateHandler(commentId, text, targetLanguage)
                : Task.FromResult(new YouTubeCommentTranslationResult(false, ErrorMessage: "Not configured"));
        }

        public sealed class Pending(
            YouTubeCommentSort sort,
            int count,
            bool isFirstPage,
            CancellationToken token)
        {
            public YouTubeCommentSort Sort { get; } = sort;
            public int Count { get; } = count;
            public CancellationToken Token { get; } = token;
            public bool IsFirstPage { get; } = isFirstPage;

            public TaskCompletionSource<YouTubeCommentsResult> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public sealed class PendingReplies(string parentCommentId)
        {
            public string ParentCommentId { get; } = parentCommentId;

            public TaskCompletionSource<YouTubeCommentsResult> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class StubPreferencesService(AppPreferences preferences)
        : IPreferencesService
    {
        private AppPreferences _preferences = preferences;

        public event EventHandler<AppPreferences>? PreferencesChanged;

        public AppPreferences GetPreferences()
        {
            return _preferences;
        }

        public void SavePreferences(AppPreferences updated)
        {
            _preferences = updated;
            PreferencesChanged?.Invoke(this, updated);
        }
    }
}