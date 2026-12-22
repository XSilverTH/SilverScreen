using SilverScreen.Browsing.Components;

namespace SilverScreen.Tests.Browsing.Components;

public sealed class VideoListViewTests
{
    [Fact]
    public void ShouldLoadMore_ReturnsFalse_WhenLayoutNotMeasuredOrEmpty()
    {
        Assert.False(VideoListView.ShouldLoadMore(0, 0, 0, 12, 32));
        Assert.False(VideoListView.ShouldLoadMore(0, 1080, 0, 12, 32));
        Assert.False(VideoListView.ShouldLoadMore(0, 0, 800, 12, 32));
        Assert.False(VideoListView.ShouldLoadMore(0, 1080, 800, 0, 32));
    }

    [Fact]
    public void ShouldLoadMore_ReturnsTrue_WhenFirstBatchDoesNotFillFullscreenViewport()
    {
        // Fullscreen 1440p viewport with only 12 videos (~600px tall < 1360px viewport)
        Assert.True(VideoListView.ShouldLoadMore(0, 1360, 600, 12, 56));
    }

    [Fact]
    public void ShouldLoadMore_ReturnsTrue_WhenBelowTargetBatchSizeEvenIfScrollable()
    {
        // Narrower window where 12 items already scroll, but still below the target batch size of 32
        Assert.True(VideoListView.ShouldLoadMore(0, 720, 2400, 12, 32));
    }

    [Fact]
    public void ShouldLoadMore_ReturnsTrue_WhenFullscreenNeedsScrollBufferAboveTargetBatch()
    {
        // 56 items loaded (= targetBatchSize), but on a tall fullscreen window Upper (2200) is
        // still within PageSize (1360) + 1.25 * PageSize (1700) = 3060
        Assert.True(VideoListView.ShouldLoadMore(0, 1360, 2200, 56, 56));
    }

    [Fact]
    public void ShouldLoadMore_ReturnsFalse_OnceBatchAndViewportBufferAreFilled()
    {
        // 48 items loaded (>= 32 target) and plenty of content buffered below viewport
        Assert.False(VideoListView.ShouldLoadMore(0, 900, 3200, 48, 32));
    }

    [Fact]
    public void ShouldLoadMore_ReturnsTrue_WhenScrolledWithinPrefetchDistanceOfBottom()
    {
        // PageSize = 900 -> prefetchDistance = 1125; bottom is at 3200, so value 1200 + 900 = 2100 >= 2075
        Assert.True(VideoListView.ShouldLoadMore(1200, 900, 3200, 48, 32));
        Assert.False(VideoListView.ShouldLoadMore(1000, 900, 3200, 48, 32));
    }
}
