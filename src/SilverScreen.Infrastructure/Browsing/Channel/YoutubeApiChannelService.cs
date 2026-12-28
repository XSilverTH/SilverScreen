using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;
using YoutubeAPI.Clients;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.ValueTypes;
using ApiChannelVideoSort = YoutubeAPI.Models.Enums.ChannelVideoSort;
using LiveBroadcastState = YoutubeAPI.Models.Enums.LiveBroadcastState;
using ApiVideoSummary = YoutubeAPI.Models.Videos.VideoSummary;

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

    private readonly SingleflightGroup<(string ChannelKey, ChannelVideoSort Sort), ChannelPage> _inFlightFirstPages =
        new();

    private readonly BoundedLruCache<string, CachedChannelMetadata> _metadataCache =
        new(MaxCachedChannels, StringComparer.Ordinal, timeProvider);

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

                return await _inFlightFirstPages.RunAsync(
                    (channelKey, sort),
                    () => ExecuteFirstPageAsync(
                        client, channelReference, channelKey, channelUrl, fallbackName, apiSort, (channelKey, sort)),
                    cancellationToken).ConfigureAwait(false);
            }

            var videosPage = await client.Channels.GetVideosPageAsync(continuation, cancellationToken)
                .ConfigureAwait(false);
            return BuildChannelPage(channelUrl, fallbackName, null, null, null, apiSort, videosPage);
        }
        catch (Exception exception) when (exception is YouTubeException or FormatException or ArgumentException)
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

    public async Task<ChannelTabPage<VideoSummary>> GetLivePageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken)
    {
        var channels = _clientProvider.GetClient().Channels;
        var page = continuationToken is null
            ? await channels.GetLiveStreamsPageAsync(
                ChannelReference.Parse(channel), ApiChannelVideoSort.Newest, cancellationToken).ConfigureAwait(false)
            : await channels.GetLiveStreamsPageAsync(ChannelLiveStreamsContinuation.Import(continuationToken),
                cancellationToken).ConfigureAwait(false);

        return new ChannelTabPage<VideoSummary>(page.Items.Select(MapBroadcast).ToArray(), page.Next?.Export());
    }

    public async Task<ChannelTabPage<ChannelPlaylist>> GetPlaylistsPageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken)
    {
        var client = _clientProvider.GetClient().Channels;
        var page = continuationToken is null
            ? await client.GetPlaylistsPageAsync(channel, cancellationToken).ConfigureAwait(false)
            : await client
                .GetPlaylistsPageAsync(ChannelPlaylistsContinuation.Import(continuationToken), cancellationToken)
                .ConfigureAwait(false);

        var playlists = new ChannelPlaylist[page.Items.Count];
        for (var i = 0; i < playlists.Length; i++)
        {
            var playlist = page.Items[i];
            playlists[i] = new ChannelPlaylist(playlist.Id.Value, playlist.Title, playlist.ItemCount,
                ThumbnailResolutionSelector.SelectCardThumbnail(playlist.Thumbnails));
        }

        return new ChannelTabPage<ChannelPlaylist>(playlists, page.Next?.Export());
    }

    public async Task<ChannelTabPage<ChannelPlaylistItem>?> GetPlaylistItemsPageAsync(
        string playlistId, string? continuationToken, CancellationToken cancellationToken)
    {
        var client = _clientProvider.GetClient().Playlists;
        try
        {
            var page = continuationToken is null
                ? await client.GetItemsPageAsync(playlistId, cancellationToken).ConfigureAwait(false)
                : await client.GetItemsPageAsync(PlaylistItemsContinuation.Import(continuationToken), cancellationToken)
                    .ConfigureAwait(false);

            var items = new ChannelPlaylistItem[page.Items.Count];
            for (var i = 0; i < items.Length; i++)
            {
                var item = page.Items[i];
                var video = item is { IsAvailable: true, Video: { } playable }
                    ? YoutubeApiFeedHelpers.MapVideo(playable)
                    : null;
                items[i] = new ChannelPlaylistItem(item.DisplayTitle, video, item.UnavailableReason);
            }

            return new ChannelTabPage<ChannelPlaylistItem>(items, page.Next?.Export());
        }
        catch (YouTubeException ex) when (continuationToken is null &&
                                          ex is ResourceNotFoundException or ResourceUnavailableException
                                              or PermissionDeniedException)
        {
            return null;
        }
    }

    public async Task<ChannelTabPage<FeaturedChannel>> GetFeaturedChannelsPageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken = default)
    {
        var client = _clientProvider.GetClient().Channels;
        var page = continuationToken is null
            ? await client.GetFeaturedChannelsPageAsync(channel, cancellationToken).ConfigureAwait(false)
            : await client.GetFeaturedChannelsPageAsync(FeaturedChannelsContinuation.Import(continuationToken),
                cancellationToken).ConfigureAwait(false);

        var items = page.Items;
        var channels = new FeaturedChannel[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            channels[i] = new FeaturedChannel(item.Title, item.Url.AbsoluteUri, item.Handle,
                ThumbnailResolutionSelector.SelectAvatarThumbnail(item.Thumbnails), item.SubscriberCount);
        }

        return new ChannelTabPage<FeaturedChannel>(channels, page.Next?.Export());
    }

    internal static VideoSummary MapBroadcast(ApiVideoSummary broadcast)
    {
        var video = YoutubeApiFeedHelpers.MapVideo(broadcast);
        return video with
        {
            ChannelName = video.ChannelName == broadcast.Channel.Id.Value ? string.Empty : video.ChannelName,
            BroadcastState = broadcast.LiveState switch
            {
                LiveBroadcastState.Live => VideoBroadcastState.Live,
                LiveBroadcastState.Upcoming => VideoBroadcastState.Upcoming,
                LiveBroadcastState.Ended => VideoBroadcastState.Replay,
                _ => VideoBroadcastState.None
            },
            ScheduledStartTime = broadcast.ScheduledStartTime
        };
    }

    private async Task<ChannelSubscriptionResult> SetSubscriptionAsync(
        string channelIdOrUrl,
        bool subscribe,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(channelIdOrUrl))
            return new ChannelSubscriptionResult(false, !subscribe, "Invalid channel.");

        if (sessionService is not null && !SessionGate.RequireSignedIn(sessionService))
            return new ChannelSubscriptionResult(false, !subscribe, "Sign in to subscribe to channels.");

        try
        {
            var client = _clientProvider.GetAuthenticatedClient();
            var resolvedChannelId = await MutateSubscriptionAsync(
                client.Channels, channelIdOrUrl, subscribe, cancellationToken).ConfigureAwait(false);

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
        catch (YouTubeException exception) when (YoutubeApiFeedHelpers.IsAuthenticationFailure(exception))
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
            : (await channels.GetAsync(ChannelReference.Parse(channelIdOrUrl), cancellationToken)
                .ConfigureAwait(false)).Id;
        var canonicalReference = ChannelReference.FromId(resolvedChannelId);

        if (subscribe)
            await channels.SubscribeAsync(canonicalReference, cancellationToken).ConfigureAwait(false);
        else
            await channels.UnsubscribeAsync(canonicalReference, cancellationToken).ConfigureAwait(false);

        return resolvedChannelId;
    }

    private async Task<ChannelPage> ExecuteFirstPageAsync(
        YouTubeClient client,
        ChannelReference channelReference,
        string channelKey,
        string channelUrl,
        string fallbackName,
        ApiChannelVideoSort apiSort,
        (string ChannelKey, ChannelVideoSort Sort) flightKey)
    {
        if (_firstPageCache.TryGetValue(flightKey, out var cachedPage) &&
            ReferenceEquals(cachedPage.Client, client))
            return cachedPage.Page;

        // Fetch the videos tab first: YoutubeAPI populates its internal channel metadata cache
        // from the same browse response header, making Channels.GetAsync a zero-latency hit.
        var videosPage = await client.Channels
            .GetVideosPageAsync(channelReference, apiSort, CancellationToken.None)
            .ConfigureAwait(false);

        if (!_metadataCache.TryGetValue(channelKey, out var metadata) || !ReferenceEquals(metadata.Client, client))
        {
            var apiMetadata = await client.Channels
                .GetAsync(channelReference, CancellationToken.None)
                .ConfigureAwait(false);

            var subscribed = apiMetadata.IsSubscribed ??
                             (await GetSubscribedChannelIdsAsync(client).ConfigureAwait(false))
                             ?.Contains(apiMetadata.Id.Value);

            metadata = new CachedChannelMetadata(
                client,
                apiMetadata.Id.Value,
                apiMetadata.Title,
                string.IsNullOrWhiteSpace(apiMetadata.Description) ? null : apiMetadata.Description,
                ThumbnailResolutionSelector.SelectAvatarThumbnail(apiMetadata.Thumbnails),
                apiMetadata.SubscriberCount,
                subscribed,
                ThumbnailResolutionSelector.SelectBannerThumbnail(apiMetadata.Banners),
                string.IsNullOrWhiteSpace(apiMetadata.Handle) ? null : apiMetadata.Handle);
            _metadataCache.Set(channelKey, metadata, MetadataCacheTtl);
            if (!string.Equals(channelKey, metadata.ChannelId, StringComparison.Ordinal))
                _metadataCache.Set(metadata.ChannelId, metadata, MetadataCacheTtl);
        }

        var isSubscribed = metadata.IsSubscribed ??
                           (await GetSubscribedChannelIdsAsync(client).ConfigureAwait(false))
                           ?.Contains(metadata.ChannelId);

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

    private async Task<HashSet<string>?> GetSubscribedChannelIdsAsync(YouTubeClient client)
    {
        if (sessionService is null || !SessionGate.RequireSignedIn(sessionService))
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
            for (var pageCount = 1; next is not null && pageCount < MaxSubscribedChannelPages; pageCount++)
            {
                page = await client.Account.GetSubscribedChannelsPageAsync(next, CancellationToken.None)
                    .ConfigureAwait(false);
                foreach (var item in page.Items)
                    ids.Add(item.Id.Value);
                next = page.Next;
            }

            _subscribedChannelsCache = new CachedSubscribedChannels(
                client, ids, _timeProvider.GetUtcNow() + SubscribedChannelsCacheTtl);
            return ids;
        }
        catch (Exception exception)
        {
            Logger.Debug(exception, "Could not determine channel subscription status");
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
            .Where(static video => !video.IsShort)
            .DistinctBy(static video => video.Id)
            .Select(video => YoutubeApiFeedHelpers.MapVideo(video, channelName))
            .ToArray();
        var status = videos.Length == 0 ? "This channel has no videos to show." : null;

        return new ChannelPage(
            channelUrl,
            channelName,
            description,
            avatarUrl,
            subscriberCount,
            videos,
            ToCoreSort(apiSort),
            status,
            true,
            videosPage.Next?.Export(),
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