using System.Collections.Concurrent;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;
using YoutubeAPI.Clients;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.ValueTypes;
using YoutubeAPI.Models.Videos;
using ApiChannelVideoSort = YoutubeAPI.Models.Enums.ChannelVideoSort;
using ApiVideoSummary = YoutubeAPI.Models.Videos.VideoSummary;
using VideoSummary = SilverScreen.Core.Domain.VideoSummary;

namespace SilverScreen.Infrastructure.Browsing.Channel;

/// <summary>
///     Loads YouTube channel metadata and videos through the configured YoutubeAPI client,
///     caching channel metadata and initial pages briefly to eliminate redundant round-trips.
/// </summary>
public sealed class YoutubeApiChannelService(
    IYouTubeClientProvider clientProvider,
    ISessionService? sessionService = null,
    TimeProvider? timeProvider = null) : IChannelService
{
    private const int MaxCachedChannels = 16;
    private const int MaxCachedFirstPages = 8;
    private const int MaxSubscribedChannelPages = 20;
    private static readonly TimeSpan MetadataCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FirstPageCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SubscribedChannelsCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiChannelService>();

    private readonly IYouTubeClientProvider _clientProvider =
        clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));

    private readonly BoundedLruCache<(string ChannelKey, ChannelVideoSort Sort), CachedFirstPage> _firstPageCache =
        new(MaxCachedFirstPages, timeProvider: timeProvider);

    private readonly ConcurrentDictionary<(string ChannelKey, ChannelVideoSort Sort), Lazy<Task<ChannelPage>>>
        _inFlightFirstPages = new();

    private readonly BoundedLruCache<string, CachedChannelMetadata> _metadataCache =
        new(MaxCachedChannels, StringComparer.Ordinal, timeProvider);

    private readonly ISessionService? _sessionService = sessionService;
    private readonly SemaphoreSlim _subscribedChannelsGate = new(1, 1);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private CachedSubscribedChannels? _subscribedChannelsCache;

    public async Task<ChannelPage> GetChannelAsync(
        string channelUrl,
        string fallbackName,
        ChannelVideoSort sort,
        string? continuationToken,
        int count,
        CancellationToken cancellationToken)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(channelUrl);
            var channelReference = ChannelReference.Parse(channelUrl);
            var client = _clientProvider.GetClient();
            var continuation = continuationToken is null
                ? null
                : ChannelVideosContinuation.Import(continuationToken);
            var apiSort = continuation?.Sort ?? ToApiSort(sort);
            var channelKey = channelReference.Value;

            if (continuation is null)
            {
                if (_firstPageCache.TryGetValue((channelKey, sort), out var cachedPage) &&
                    ReferenceEquals(cachedPage.Client, client))
                {
                    Logger.Debug("Channel first-page cache hit");
                    return cachedPage.Page;
                }

                return await LoadFirstPageCoalescedAsync(
                    client,
                    channelReference,
                    channelKey,
                    channelUrl,
                    fallbackName,
                    sort,
                    apiSort,
                    cancellationToken).ConfigureAwait(false);
            }

            var videosPage = await client.Channels.GetVideosPageAsync(continuation, cancellationToken)
                .ConfigureAwait(false);
            return BuildChannelPage(
                channelUrl,
                fallbackName,
                null,
                null,
                null,
                apiSort,
                videosPage);
        }
        catch (FormatException exception)
        {
            Logger.Warning(exception, "Invalid YouTube channel or continuation reference");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
        catch (ArgumentException exception)
        {
            Logger.Warning(exception, "Invalid YouTube channel reference");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
        catch (AuthenticationRequiredException exception)
        {
            Logger.Warning(exception, "YouTube channel request requires authentication");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
        catch (AuthenticationExpiredException exception)
        {
            Logger.Warning(exception, "YouTube channel authentication expired");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
        catch (PermissionDeniedException exception)
        {
            Logger.Warning(exception, "YouTube denied channel request");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
        catch (ResourceNotFoundException exception)
        {
            Logger.Warning(exception, "YouTube channel was not found");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
        catch (RateLimitedException exception)
        {
            Logger.Warning(exception, "YouTube channel request was rate limited");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
        catch (YouTubeException exception)
        {
            Logger.Warning(exception, "YouTube channel request failed");
            return ChannelPage.Failed(channelUrl, fallbackName, sort, "Could not load channel.");
        }
    }

    public Task<ChannelSubscriptionResult> SubscribeAsync(
        string channelIdOrUrl,
        CancellationToken cancellationToken = default)
    {
        return SetSubscriptionAsync(channelIdOrUrl, true, cancellationToken);
    }

    public Task<ChannelSubscriptionResult> UnsubscribeAsync(
        string channelIdOrUrl,
        CancellationToken cancellationToken = default)
    {
        return SetSubscriptionAsync(channelIdOrUrl, false, cancellationToken);
    }

    private async Task<ChannelSubscriptionResult> SetSubscriptionAsync(
        string channelIdOrUrl,
        bool subscribe,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(channelIdOrUrl))
            return new ChannelSubscriptionResult(false, !subscribe, "Invalid channel.");

        if (_sessionService is not null && !SessionGate.RequireSignedIn(_sessionService))
            return new ChannelSubscriptionResult(false, !subscribe, "Sign in to subscribe to channels.");

        try
        {
            var client = _clientProvider.GetAuthenticatedClient();
            var resolvedChannelId = await MutateSubscriptionAsync(
                client.Channels,
                channelIdOrUrl,
                subscribe,
                cancellationToken).ConfigureAwait(false);

            UpdateSubscribedChannelsCache(client, resolvedChannelId.Value, subscribe);
            if (_metadataCache.TryGetValue(resolvedChannelId.Value, out var existingMetadata) &&
                ReferenceEquals(existingMetadata.Client, client))
                _metadataCache.Set(resolvedChannelId.Value, existingMetadata with { IsSubscribed = subscribe },
                    MetadataCacheTtl);
            _firstPageCache.Clear();

            return new ChannelSubscriptionResult(true, subscribe, null, resolvedChannelId.Value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is AuthenticationRequiredException or AuthenticationExpiredException
                                              or PermissionDeniedException)
        {
            Logger.Warning(exception, "YouTube authentication rejected while updating channel subscription");
            return new ChannelSubscriptionResult(false, !subscribe,
                "Your YouTube session expired. Please sign in again.");
        }
        catch (Exception exception) when (exception is YouTubeException or FormatException or ArgumentException)
        {
            Logger.Warning(exception, "Failed to update channel subscription (subscribe={Subscribe})", subscribe);
            return new ChannelSubscriptionResult(false, !subscribe,
                subscribe ? "Could not subscribe to channel." : "Could not unsubscribe from channel.");
        }
    }

    internal static async Task<ChannelId> MutateSubscriptionAsync(
        IChannelsClient channels,
        string channelIdOrUrl,
        bool subscribe,
        CancellationToken cancellationToken)
    {
        var resolvedChannelId = ChannelId.TryParse(channelIdOrUrl, out var parsedId)
            ? parsedId
            : (await channels.GetAsync(
                ChannelReference.Parse(channelIdOrUrl),
                cancellationToken).ConfigureAwait(false)).Id;
        var canonicalReference = ChannelReference.FromId(resolvedChannelId);

        if (subscribe)
            await channels.SubscribeAsync(canonicalReference, cancellationToken).ConfigureAwait(false);
        else
            await channels.UnsubscribeAsync(canonicalReference, cancellationToken).ConfigureAwait(false);

        return resolvedChannelId;
    }

    private async Task<ChannelPage> LoadFirstPageCoalescedAsync(
        YouTubeClient client,
        ChannelReference channelReference,
        string channelKey,
        string channelUrl,
        string fallbackName,
        ChannelVideoSort sort,
        ApiChannelVideoSort apiSort,
        CancellationToken cancellationToken)
    {
        var flightKey = (channelKey, sort);
        Lazy<Task<ChannelPage>>? created = null;
        var lazy = _inFlightFirstPages.GetOrAdd(flightKey, _ =>
        {
            created = new Lazy<Task<ChannelPage>>(
                () => ExecuteFirstPageAsync(
                    client,
                    channelReference,
                    channelKey,
                    channelUrl,
                    fallbackName,
                    sort,
                    apiSort,
                    flightKey,
                    created!),
                LazyThreadSafetyMode.ExecutionAndPublication);
            return created;
        });

        return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ChannelPage> ExecuteFirstPageAsync(
        YouTubeClient client,
        ChannelReference channelReference,
        string channelKey,
        string channelUrl,
        string fallbackName,
        ChannelVideoSort sort,
        ApiChannelVideoSort apiSort,
        (string ChannelKey, ChannelVideoSort Sort) flightKey,
        Lazy<Task<ChannelPage>> self)
    {
        try
        {
            if (_firstPageCache.TryGetValue(flightKey, out var cachedPage) &&
                ReferenceEquals(cachedPage.Client, client))
                return cachedPage.Page;

            CachedChannelMetadata? metadata;
            if (!_metadataCache.TryGetValue(channelKey, out metadata) ||
                !ReferenceEquals(metadata.Client, client))
            {
                // Fetch the videos tab first: YoutubeAPI populates its internal channel metadata cache
                // from the same browse response header, making the subsequent Channels.GetAsync call
                // a zero-latency cache hit instead of a duplicate browse round-trip.
                var videosPage = await client.Channels
                    .GetVideosPageAsync(channelReference, apiSort, CancellationToken.None)
                    .ConfigureAwait(false);
                var apiMetadata = await client.Channels
                    .GetAsync(channelReference, CancellationToken.None)
                    .ConfigureAwait(false);

                var isSubscribed = apiMetadata.IsSubscribed;
                if (isSubscribed is null)
                {
                    var subscribedChannelIds = await GetSubscribedChannelIdsAsync(client).ConfigureAwait(false);
                    isSubscribed = subscribedChannelIds?.Contains(apiMetadata.Id.Value);
                }

                metadata = new CachedChannelMetadata(
                    client,
                    apiMetadata.Id.Value,
                    apiMetadata.Title,
                    string.IsNullOrWhiteSpace(apiMetadata.Description) ? null : apiMetadata.Description,
                    ThumbnailResolutionSelector.SelectAvatarThumbnail(apiMetadata.Thumbnails),
                    apiMetadata.SubscriberCount,
                    isSubscribed,
                    ThumbnailResolutionSelector.SelectBannerThumbnail(apiMetadata.Banners),
                    string.IsNullOrWhiteSpace(apiMetadata.Handle) ? null : apiMetadata.Handle);
                _metadataCache.Set(channelKey, metadata, MetadataCacheTtl);
                if (!string.Equals(channelKey, metadata.ChannelId, StringComparison.Ordinal))
                    _metadataCache.Set(metadata.ChannelId, metadata, MetadataCacheTtl);

                var page = BuildChannelPage(
                    channelUrl,
                    string.IsNullOrWhiteSpace(metadata.Title) ? fallbackName : metadata.Title,
                    metadata.Description,
                    metadata.AvatarUrl,
                    metadata.SubscriberCount,
                    apiSort,
                    videosPage,
                    metadata.ChannelId,
                    isSubscribed,
                    metadata.BannerUrl,
                    metadata.Handle);
                _firstPageCache.Set(flightKey, new CachedFirstPage(client, page), FirstPageCacheTtl);
                return page;
            }
            else
            {
                var videosPage = await client.Channels
                    .GetVideosPageAsync(channelReference, apiSort, CancellationToken.None)
                    .ConfigureAwait(false);
                var isSubscribed = metadata.IsSubscribed;
                if (isSubscribed is null)
                {
                    var subscribedChannelIds = await GetSubscribedChannelIdsAsync(client).ConfigureAwait(false);
                    isSubscribed = subscribedChannelIds?.Contains(metadata.ChannelId);
                }

                var page = BuildChannelPage(
                    channelUrl,
                    string.IsNullOrWhiteSpace(metadata.Title) ? fallbackName : metadata.Title,
                    metadata.Description,
                    metadata.AvatarUrl,
                    metadata.SubscriberCount,
                    apiSort,
                    videosPage,
                    metadata.ChannelId,
                    isSubscribed,
                    metadata.BannerUrl,
                    metadata.Handle);
                _firstPageCache.Set(flightKey, new CachedFirstPage(client, page), FirstPageCacheTtl);
                return page;
            }
        }
        finally
        {
            _inFlightFirstPages.TryRemove(
                new KeyValuePair<(string ChannelKey, ChannelVideoSort Sort), Lazy<Task<ChannelPage>>>(flightKey, self));
        }
    }

    private async Task<HashSet<string>?> GetSubscribedChannelIdsAsync(YouTubeClient client)
    {
        if (_sessionService is null || !SessionGate.RequireSignedIn(_sessionService))
            return null;

        var now = _timeProvider.GetUtcNow();
        var cached = Volatile.Read(ref _subscribedChannelsCache);
        if (cached is not null && ReferenceEquals(cached.Client, client) && now < cached.ExpiresAt)
            return cached.ChannelIds;

        await _subscribedChannelsGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            cached = _subscribedChannelsCache;
            if (cached is not null && ReferenceEquals(cached.Client, client) && now < cached.ExpiresAt)
                return cached.ChannelIds;

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var page = await client.Account.GetSubscribedChannelsPageAsync(CancellationToken.None)
                .ConfigureAwait(false);
            foreach (var item in page.Items)
                ids.Add(item.Id.Value);

            var next = page.Next;
            var pageCount = 1;
            while (next is not null && pageCount < MaxSubscribedChannelPages)
            {
                page = await client.Account.GetSubscribedChannelsPageAsync(next, CancellationToken.None)
                    .ConfigureAwait(false);
                foreach (var item in page.Items)
                    ids.Add(item.Id.Value);
                next = page.Next;
                pageCount++;
            }

            _subscribedChannelsCache = new CachedSubscribedChannels(
                client,
                ids,
                _timeProvider.GetUtcNow() + SubscribedChannelsCacheTtl);
            return ids;
        }
        catch (Exception exception) when (exception is YouTubeException or OperationCanceledException)
        {
            Logger.Debug(exception, "Could not determine channel subscription status");
            return null;
        }
        catch (Exception exception)
        {
            Logger.Debug(exception, "Unexpected error checking channel subscription status");
            return null;
        }
        finally
        {
            _subscribedChannelsGate.Release();
        }
    }

    private void UpdateSubscribedChannelsCache(YouTubeClient client, string channelId, bool isSubscribed)
    {
        var cached = Volatile.Read(ref _subscribedChannelsCache);
        if (cached is null || !ReferenceEquals(cached.Client, client))
            return;

        var updated = new HashSet<string>(cached.ChannelIds, StringComparer.Ordinal);
        if (isSubscribed)
            updated.Add(channelId);
        else
            updated.Remove(channelId);

        Volatile.Write(ref _subscribedChannelsCache, cached with { ChannelIds = updated });
    }

    private static ChannelPage BuildChannelPage(
        string channelUrl,
        string channelName,
        string? description,
        string? avatarUrl,
        long? subscriberCount,
        ApiChannelVideoSort apiSort,
        Page<ApiVideoSummary, ChannelVideosContinuation> videosPage,
        string? channelId = null,
        bool? isSubscribed = null,
        string? bannerUrl = null,
        string? handle = null)
    {
        var videos = videosPage.Items
            .Where(video => !video.IsShort)
            .DistinctBy(video => video.Id)
            .Select(video => MapVideo(video, channelName, video.PlaybackProgress))
            .ToArray();
        var nextContinuationToken = videosPage.Next?.Export();
        var resultSort = ToCoreSort(apiSort);
        var status = videos.Length == 0 ? "This channel has no videos to show." : null;

        return new ChannelPage(
            channelUrl,
            channelName,
            description,
            avatarUrl,
            subscriberCount,
            videos,
            resultSort,
            status,
            true,
            nextContinuationToken,
            channelId,
            isSubscribed,
            bannerUrl,
            handle);
    }

    private static ApiChannelVideoSort ToApiSort(ChannelVideoSort sort)
    {
        return sort switch
        {
            ChannelVideoSort.Newest => ApiChannelVideoSort.Newest,
            ChannelVideoSort.Oldest => ApiChannelVideoSort.Oldest,
            ChannelVideoSort.Popular => ApiChannelVideoSort.Popular,
            _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown channel video sort.")
        };
    }

    private static ChannelVideoSort ToCoreSort(ApiChannelVideoSort sort)
    {
        return sort switch
        {
            ApiChannelVideoSort.Newest => ChannelVideoSort.Newest,
            ApiChannelVideoSort.Oldest => ChannelVideoSort.Oldest,
            ApiChannelVideoSort.Popular => ChannelVideoSort.Popular,
            _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown channel video sort.")
        };
    }

    private static VideoSummary MapVideo(
        ApiVideoSummary video,
        string channelName,
        VideoPlaybackProgress? playbackProgress)
    {
        var thumbnailUrl = ThumbnailResolutionSelector.SelectCardThumbnail(video.Thumbnails);
        var publishedAt = video.PublishedAt;
        var approximateUploadDate = publishedAt is { } value
            ? (DateOnly?)DateOnly.FromDateTime(value.DateTime)
            : null;

        var channels = YoutubeApiFeedHelpers.MapChannels(video.Channels);
        return new VideoSummary(
            video.Id.Value,
            video.Title,
            channels.Count > 1 ? video.Channel.Title : channelName,
            video.Duration ?? TimeSpan.Zero,
            thumbnailUrl,
            video.IsShort,
            video.Url.ToString(),
            approximateUploadDate,
            publishedAt,
            video.Channel.Url.ToString(),
            YouTubePlaybackProgressMapper.Map(playbackProgress),
            Channels: channels,
            ViewCount: video.Statistics.ViewCount);
    }

    private sealed record CachedChannelMetadata(
        YouTubeClient Client,
        string ChannelId,
        string Title,
        string? Description,
        string? AvatarUrl,
        long? SubscriberCount,
        bool? IsSubscribed = null,
        string? BannerUrl = null,
        string? Handle = null);

    private sealed record CachedFirstPage(YouTubeClient Client, ChannelPage Page);

    private sealed record CachedSubscribedChannels(
        YouTubeClient Client,
        HashSet<string> ChannelIds,
        DateTimeOffset ExpiresAt);
}