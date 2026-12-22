using System.Runtime.CompilerServices;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Channels;
using YoutubeAPI.Models.Common;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.Streams;
using YoutubeAPI.Models.ValueTypes;
using YoutubeAPI.Models.Videos;

namespace SilverScreen.Tests.YouTube;

public sealed class YoutubeApiMediaResolverTests
{
    [Fact]
    public async Task ResolveMediaAsync_InvalidVideoId_ReturnsFailureWithoutCallingApi()
    {
        var apiCalls = 0;
        using var resolver = CreateResolver((_, _) =>
        {
            apiCalls++;
            throw new InvalidOperationException("Should not be called");
        });

        var result = await resolver.ResolveMediaAsync("invalid id with spaces");

        var failure = Assert.IsType<YouTubeMediaResolutionResult.Failure>(result.Value);
        Assert.Equal("Media is unavailable for this video.", failure.StatusMessage);
        Assert.Equal(0, apiCalls);
    }

    [Fact]
    public async Task ResolveMediaAsync_CachesManifestForQualitySwitchesAndTracks()
    {
        var calls = 0;
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1757000000);
        var clock = new FakeTimeProvider(baseTime);
        var manifest = CreateManifest(baseTime + TimeSpan.FromHours(6));
        using var resolver = CreateResolver(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(manifest);
            },
            timeProvider: clock);

        var r1080 = await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p");
        var r720 = await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "720p");
        var tracks = await resolver.GetQualityTracksAsync("dQw4w9WgXcQ");

        Assert.Equal(1, calls);
        var s1 = Assert.IsType<YouTubeMediaResolutionResult.Success>(r1080.Value);
        var s2 = Assert.IsType<YouTubeMediaResolutionResult.Success>(r720.Value);
        Assert.Contains("itag=137", s1.Media.VideoUrl);
        Assert.Contains("itag=136", s2.Media.VideoUrl);
        Assert.Equal(["1080p60", "720p"], tracks);
    }

    [Fact]
    public async Task ResolveMediaAsync_RespectsCodecPreferenceChangeOnCachedManifest()
    {
        var calls = 0;
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1757000000);
        var clock = new FakeTimeProvider(baseTime);
        var prefs = new FakePreferencesService(new AppPreferences
        {
            Quality = VideoQuality.P1080,
            PreferredCodec = PreferredVideoCodec.H264
        });
        var manifest = CreateManifest(baseTime + TimeSpan.FromHours(6));
        using var resolver = CreateResolver(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(manifest);
            },
            preferences: prefs,
            timeProvider: clock);

        var h264Result = await resolver.ResolveMediaAsync("dQw4w9WgXcQ");
        prefs.Current = prefs.Current with { PreferredCodec = PreferredVideoCodec.Vp9 };
        var vp9Result = await resolver.ResolveMediaAsync("dQw4w9WgXcQ");

        Assert.Equal(1, calls);
        var s1 = Assert.IsType<YouTubeMediaResolutionResult.Success>(h264Result.Value);
        var s2 = Assert.IsType<YouTubeMediaResolutionResult.Success>(vp9Result.Value);
        Assert.Contains("itag=137", s1.Media.VideoUrl);
        Assert.Contains("itag=248", s2.Media.VideoUrl);
    }

    [Fact]
    public async Task ResolveMediaAsync_RefreshesWhenNearExpiryOrForceRefreshOrInvalidated()
    {
        var calls = 0;
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1757000000);
        var clock = new FakeTimeProvider(baseTime);
        using var resolver = CreateResolver(
            (_, _) =>
            {
                var n = Interlocked.Increment(ref calls);
                var expiry = clock.GetUtcNow() + TimeSpan.FromMinutes(10);
                return Task.FromResult(CreateManifest(expiry, n));
            },
            timeProvider: clock);

        var first = Assert.IsType<YouTubeMediaResolutionResult.Success>(
            (await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p")).Value);
        Assert.Contains("v=1", first.Media.VideoUrl);

        // Advance within 30s safety margin before 10m expiry -> triggers refresh
        clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(31));
        var refreshed = Assert.IsType<YouTubeMediaResolutionResult.Success>(
            (await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p")).Value);
        Assert.Contains("v=2", refreshed.Media.VideoUrl);

        // Force refresh bypasses valid cache
        var forced = Assert.IsType<YouTubeMediaResolutionResult.Success>(
            (await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p", true)).Value);
        Assert.Contains("v=3", forced.Media.VideoUrl);

        // Invalidate evicts cache
        resolver.Invalidate("dQw4w9WgXcQ");
        var afterInvalidate = Assert.IsType<YouTubeMediaResolutionResult.Success>(
            (await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p")).Value);
        Assert.Contains("v=4", afterInvalidate.Media.VideoUrl);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task ResolveMediaAsync_PreservesCachedDetailsAcrossStreamManifestRefresh()
    {
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1757000000);
        var clock = new FakeTimeProvider(baseTime);
        var detailsCalls = 0;
        using var resolver = CreateResolver(
            (_, _) => Task.FromResult(CreateManifest(clock.GetUtcNow() + TimeSpan.FromMinutes(5))),
            (id, _) =>
            {
                Interlocked.Increment(ref detailsCalls);
                return Task.FromResult(CreateVideo(id, "Cached Title", "Cached Channel", "Cached Description"));
            },
            timeProvider: clock);

        var details = await resolver.GetVideoDetailsAsync("dQw4w9WgXcQ");
        Assert.True(details.IsSuccess);
        Assert.Equal("Cached Title", details.Details?.Title);

        var media = Assert.IsType<YouTubeMediaResolutionResult.Success>(
            (await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p")).Value);
        Assert.NotNull(media.Details);
        Assert.Equal("Cached Title", media.Details.Title);

        // Expire stream manifest while details cache entry is still within _cacheDuration (15m)
        clock.Advance(TimeSpan.FromMinutes(5));
        var refreshed = Assert.IsType<YouTubeMediaResolutionResult.Success>(
            (await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p")).Value);
        Assert.NotNull(refreshed.Details);
        Assert.Equal("Cached Title", refreshed.Details.Title);
        Assert.Equal(1, detailsCalls);
    }

    [Fact]
    public async Task GetVideoDetailsAsync_MapsReplayHeatmapSegments()
    {
        var heatmapSegments = new[]
        {
            new VideoReplaySegment(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(30), 0.2),
            new VideoReplaySegment(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), 1.0),
            new VideoReplaySegment(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), null)
        };
        using var resolver = CreateResolver(
            (_, _) => Task.FromResult(CreateManifest(DateTimeOffset.UtcNow.AddHours(1))),
            (id, _) =>
            {
                var video = CreateVideo(id, "Heatmap Title", "Channel", "Desc") with
                {
                    ReplayHeatmap = new VideoReplayHeatmap(id, heatmapSegments, [])
                };
                return Task.FromResult(video);
            });

        var result = await resolver.GetVideoDetailsAsync("dQw4w9WgXcQ");

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Details?.ReplayHeatmap);
        Assert.Equal(2, result.Details!.ReplayHeatmap!.Count);
        Assert.Equal(new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(30), 0.2),
            result.Details.ReplayHeatmap[0]);
        Assert.Equal(new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), 1.0),
            result.Details.ReplayHeatmap[1]);
    }

    [Theory]
    [InlineData(typeof(AuthenticationRequiredException), "sign in")]
    [InlineData(typeof(AuthenticationExpiredException), "sign-in")]
    [InlineData(typeof(ResourceNotFoundException), "unavailable")]
    [InlineData(typeof(ResourceUnavailableException), "unavailable")]
    [InlineData(typeof(HttpRequestException), "network error")]
    [InlineData(typeof(TimeoutException), "timed out")]
    public async Task ResolveMediaAsync_MapsExceptionsToClassifiableErrorMessages(Type exceptionType,
        string expectedSubstring)
    {
        using var resolver = CreateResolver((_, _) =>
        {
            Exception ex = exceptionType switch
            {
                not null when exceptionType == typeof(AuthenticationRequiredException) => new
                    AuthenticationRequiredException(
                        "Login required"),
                not null when exceptionType == typeof(AuthenticationExpiredException) => new
                    AuthenticationExpiredException(
                        "Session expired"),
                not null when exceptionType == typeof(ResourceNotFoundException) => new ResourceNotFoundException(
                    "Not found"),
                not null when exceptionType == typeof(ResourceUnavailableException) => new ResourceUnavailableException(
                    "Private video"),
                not null when exceptionType == typeof(HttpRequestException) => new HttpRequestException("DNS failed"),
                _ => new TimeoutException("Timed out")
            };
            return Task.FromException<StreamManifest>(ex);
        });

        var result = await resolver.ResolveMediaAsync("dQw4w9WgXcQ");

        var failure = Assert.IsType<YouTubeMediaResolutionResult.Failure>(result.Value);
        Assert.Contains(expectedSubstring, failure.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResolveMediaAsync_SanitizesSecretMaterialInExceptions()
    {
        const string secret = "super-secret-sapisid";
        using var resolver = CreateResolver((_, _) =>
            Task.FromException<StreamManifest>(new ResourceUnavailableException($"Cookie: SAPISID={secret}")));

        var result = await resolver.ResolveMediaAsync("dQw4w9WgXcQ");

        var failure = Assert.IsType<YouTubeMediaResolutionResult.Failure>(result.Value);
        Assert.DoesNotContain(secret, failure.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", failure.StatusMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolver_AccountSwitchDoesNotPublishLateManifestIntoNewAccountCache(bool preload)
    {
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1_757_000_000);
        var clock = new FakeTimeProvider(baseTime);
        var clientA = (YouTubeClient)RuntimeHelpers.GetUninitializedObject(typeof(YouTubeClient));
        var clientB = (YouTubeClient)RuntimeHelpers.GetUninitializedObject(typeof(YouTubeClient));
        var provider = new FakeYouTubeClientProvider(clientA);
        var firstFetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var resolver = new YoutubeApiMediaResolver(
            new FakePreferencesService(new AppPreferences()),
            async (_, _, cancellationToken) =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call != 1)
                    return CreateManifest(baseTime + TimeSpan.FromHours(6), call);

                firstFetchEntered.TrySetResult();
                await releaseFirstFetch.Task.WaitAsync(cancellationToken);

                return CreateManifest(baseTime + TimeSpan.FromHours(6), call);
            },
            (_, _) => throw new InvalidOperationException("Details fetch should not run."),
            timeProvider: clock,
            clientProvider: provider);

        Task<YouTubeMediaResolutionResult>? oldResolve = null;
        Task? oldPreload = null;
        if (preload)
            oldPreload = resolver.PreloadUpcomingAsync(["dQw4w9WgXcQ"]);
        else
            oldResolve = resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p");

        try
        {
            await firstFetchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            provider.Current = clientB;
            var accountBResult = await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p")
                .WaitAsync(TimeSpan.FromSeconds(5));
            var accountBMedia = Assert.IsType<YouTubeMediaResolutionResult.Success>(accountBResult.Value).Media;
            Assert.Contains("v=2", accountBMedia.VideoUrl);

            releaseFirstFetch.TrySetResult();
            if (preload)
            {
                await oldPreload!.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                var accountAResult = await oldResolve!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsType<YouTubeMediaResolutionResult.Failure>(accountAResult.Value);
            }

            var cachedBResult = await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p");
            var cachedBMedia = Assert.IsType<YouTubeMediaResolutionResult.Success>(cachedBResult.Value).Media;
            Assert.Equal(accountBMedia.VideoUrl, cachedBMedia.VideoUrl);
            Assert.Equal(2, calls);

            provider.Current = clientA;
            var refreshedAResult = await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p");
            var refreshedAMedia = Assert.IsType<YouTubeMediaResolutionResult.Success>(refreshedAResult.Value).Media;
            Assert.Contains("v=3", refreshedAMedia.VideoUrl);
            Assert.Equal(3, calls);
        }
        finally
        {
            releaseFirstFetch.TrySetResult();
        }
    }

    [Fact]
    public async Task PreloadUpcomingAsync_PreloadsBoundedUniqueValidIdsAndServesCacheHits()
    {
        var calls = new List<string>();
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1757000000);
        var clock = new FakeTimeProvider(baseTime);
        using var resolver = CreateResolver(
            (id, _) =>
            {
                lock (calls)
                {
                    calls.Add(id.Value);
                }

                return Task.FromResult(CreateManifest(baseTime + TimeSpan.FromHours(6)));
            },
            timeProvider: clock);

        await resolver.PreloadUpcomingAsync(
            ["invalid-id", "vid11111111", "vid11111111", "vid22222222", "vid33333333", "vid44444444"],
            2);

        Assert.Equal(2, calls.Count);
        Assert.Contains("vid11111111", calls);
        Assert.Contains("vid22222222", calls);

        // Subsequent ResolveMediaAsync & GetQualityTracksAsync hit cache with zero extra calls
        var resolved = await resolver.ResolveMediaAsync("vid22222222", "1080p");
        var tracks = await resolver.GetQualityTracksAsync("vid11111111");
        Assert.IsType<YouTubeMediaResolutionResult.Success>(resolved.Value);
        Assert.Equal(["1080p60", "720p"], tracks);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task PreloadUpcomingAsync_RefreshesExpiredEntryAndIgnoresPreloadFailures()
    {
        var callsById = new Dictionary<string, int>(StringComparer.Ordinal);
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1757000000);
        var clock = new FakeTimeProvider(baseTime);
        using var resolver = CreateResolver(
            (id, _) =>
            {
                lock (callsById)
                {
                    callsById[id.Value] = callsById.GetValueOrDefault(id.Value) + 1;
                }

                return id.Value == "fail1111111"
                    ? Task.FromException<StreamManifest>(new ResourceUnavailableException("Unavailable"))
                    : Task.FromResult(CreateManifest(clock.GetUtcNow() + TimeSpan.FromMinutes(5)));
            },
            timeProvider: clock);

        await resolver.PreloadUpcomingAsync(["fail1111111", "good1111111"], 2);
        Assert.Equal(1, callsById["good1111111"]);

        // Calling again while still valid skips network fetch
        await resolver.PreloadUpcomingAsync(["good1111111"], 2);
        Assert.Equal(1, callsById["good1111111"]);

        // Advancing past expiry buffer triggers fresh preload
        clock.Advance(TimeSpan.FromMinutes(5));
        await resolver.PreloadUpcomingAsync(["good1111111"], 2);
        Assert.Equal(2, callsById["good1111111"]);
    }

    [Fact]
    public async Task ResolveMediaAsync_CoalescesWithInFlightPreloadForSameVideoId()
    {
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var resolver = CreateResolver(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            fetchStarted.TrySetResult();
            await allowFinish.Task.WaitAsync(ct);
            return CreateManifest(DateTimeOffset.UtcNow + TimeSpan.FromHours(6));
        });

        var preloadTask = resolver.PreloadUpcomingAsync(["dQw4w9WgXcQ"], 1);
        try
        {
            await fetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var resolveTask = resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p");
            allowFinish.SetResult();

            await preloadTask;
            var resolved = await resolveTask;

            Assert.Equal(1, calls);
            Assert.IsType<YouTubeMediaResolutionResult.Success>(resolved.Value);
        }
        finally
        {
            allowFinish.TrySetResult();
        }
    }

    [Fact]
    public async Task ResolveMediaAsync_PropagatesAvailableAtAcrossPreloadAndResolve()
    {
        var baseTime = DateTimeOffset.FromUnixTimeSeconds(1757000000);
        var availableAt = baseTime + TimeSpan.FromSeconds(5);
        var clock = new FakeTimeProvider(baseTime);
        var manifest = CreateManifest(baseTime + TimeSpan.FromHours(6), availableAt: availableAt);
        using var resolver = CreateResolver((_, _) => Task.FromResult(manifest), timeProvider: clock);

        await resolver.PreloadUpcomingAsync(["dQw4w9WgXcQ"], 1);
        var resolved = await resolver.ResolveMediaAsync("dQw4w9WgXcQ", "1080p");

        var success = Assert.IsType<YouTubeMediaResolutionResult.Success>(resolved.Value);
        Assert.Equal(availableAt, success.Media.AvailableAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockResolutionReplacesPreloadedFastManifest(bool disableInPreferences)
    {
        const string videoId = "dQw4w9WgXcQ";
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1757000000));
        var expiresAt = clock.GetUtcNow() + TimeSpan.FromHours(6);
        var preferences = new FakePreferencesService(new AppPreferences());
        var requests = new List<bool>();
        using var resolver = new YoutubeApiMediaResolver(
            preferences,
            (_, allowExperimental, _) =>
            {
                requests.Add(allowExperimental);
                return Task.FromResult(CreateManifest(expiresAt, requests.Count,
                    experimental: allowExperimental));
            },
            (_, _) => throw new InvalidOperationException("No details needed."),
            timeProvider: clock);

        await resolver.PreloadUpcomingAsync([videoId]);
        var fast = Assert.IsType<YouTubeMediaResolutionResult.Success>(
            (await resolver.ResolveMediaAsync(videoId)).Value);
        Assert.True(fast.Media.UsedExperimentalFastStartup);
        Assert.Equal("TVHTML5", fast.Media.ClientProfile);
        Assert.Contains("v=1", fast.Media.VideoUrl);

        if (disableInPreferences)
            preferences.Current = preferences.Current with { DisableExperimentalFastStartup = true };
        var result = disableInPreferences
            ? await resolver.ResolveMediaAsync(videoId)
            : await resolver.ResolveStockMediaAsync(videoId);
        var stock = Assert.IsType<YouTubeMediaResolutionResult.Success>(result.Value);
        Assert.False(stock.Media.UsedExperimentalFastStartup);
        Assert.Contains("v=2", stock.Media.VideoUrl);

        var cached =
            Assert.IsType<YouTubeMediaResolutionResult.Success>((await resolver.ResolveMediaAsync(videoId)).Value);
        Assert.Equal(stock.Media.VideoUrl, cached.Media.VideoUrl);
        Assert.Equal([true, false], requests);
    }

    private static YoutubeApiMediaResolver CreateResolver(
        Func<VideoId, CancellationToken, Task<StreamManifest>> fetchManifest,
        Func<VideoId, CancellationToken, Task<Video>>? fetchVideo = null,
        FakePreferencesService? preferences = null,
        TimeProvider? timeProvider = null)
    {
        return new YoutubeApiMediaResolver(
            preferences ?? new FakePreferencesService(new AppPreferences { Quality = VideoQuality.P1080 }),
            (id, _, ct) => fetchManifest(id, ct),
            fetchVideo ?? ((id, _) => Task.FromResult(CreateVideo(id, "Title", "Channel", "Description"))),
            timeProvider: timeProvider);
    }

    private static StreamManifest CreateManifest(
        DateTimeOffset expiresAt,
        int version = 1,
        DateTimeOffset? availableAt = null,
        bool experimental = false)
    {
        var unix = expiresAt.ToUnixTimeSeconds();
        return new StreamManifest(
            [],
            [
                new VideoStreamInfo(
                    137,
                    $"https://rr1.googlevideo.com/videoplayback?expire={unix}&itag=137&v={version}",
                    "mp4",
                    "video/mp4",
                    4_000_000,
                    null,
                    "avc1.640028",
                    1920,
                    1080,
                    60,
                    "1080p60",
                    "avc1.640028"),
                new VideoStreamInfo(
                    248,
                    $"https://rr1.googlevideo.com/videoplayback?expire={unix}&itag=248&v={version}",
                    "webm",
                    "video/webm",
                    2_500_000,
                    null,
                    "vp09.00.41.08",
                    1920,
                    1080,
                    30,
                    "1080p",
                    "vp09.00.41.08"),
                new VideoStreamInfo(
                    136,
                    $"https://rr1.googlevideo.com/videoplayback?expire={unix}&itag=136&v={version}",
                    "mp4",
                    "video/mp4",
                    1_500_000,
                    null,
                    "avc1.4d401f",
                    1280,
                    720,
                    30,
                    "720p",
                    "avc1.4d401f")
            ],
            [
                new AudioStreamInfo(
                    251,
                    $"https://rr1.googlevideo.com/videoplayback?expire={unix}&itag=251&v={version}",
                    "webm",
                    "audio/webm",
                    160_000,
                    null,
                    "opus",
                    "opus",
                    48000,
                    2,
                    "AUDIO_QUALITY_MEDIUM")
            ],
            [
                new ClosedCaptionTrack("https://www.youtube.com/api/timedtext?v=dQw4w9WgXcQ&lang=en&fmt=vtt", "en",
                    "English", false)
            ],
            TimeSpan.FromMinutes(3),
            expiresAt,
            "Mozilla/5.0 Test",
            availableAt: availableAt)
        {
            ClientProfile = "TVHTML5",
            UsedExperimentalFastStartup = experimental
        };
    }

    private static Video CreateVideo(VideoId id, string title, string channelName, string description)
    {
        var channel = new ChannelSummary(
            new ChannelId("UC0000000000000000000000"),
            channelName,
            null,
            new Uri("https://www.youtube.com/channel/UC0000000000000000000000"),
            [],
            false,
            null);
        return new Video(
            id,
            title,
            channel,
            TimeSpan.FromMinutes(3),
            new Uri($"https://www.youtube.com/watch?v={id.Value}"),
            [],
            null,
            null,
            false,
            new VideoStatistics(null, null, null),
            description,
            [],
            null,
            LiveBroadcastState.None);
    }

    private sealed class FakeYouTubeClientProvider(YouTubeClient initial) : IYouTubeClientProvider
    {
        public YouTubeClient Current { get; set; } = initial;

        public YouTubeClient GetClient()
        {
            return Current;
        }

        public YouTubeClient GetAuthenticatedClient()
        {
            return Current;
        }
    }

    private sealed class FakePreferencesService(AppPreferences initial) : IPreferencesService
    {
        public AppPreferences Current { get; set; } = initial;

        public AppPreferences GetPreferences()
        {
            return Current;
        }

        public void SavePreferences(AppPreferences preferences)
        {
            Current = preferences;
        }

#pragma warning disable CS0067
        public event EventHandler<AppPreferences>? PreferencesChanged;
#pragma warning restore CS0067
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow()
        {
            return _utcNow;
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
        }
    }
}