using System.Net;
using Microsoft.Extensions.DependencyInjection;
using SilverScreen.Infrastructure.Domain;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Infrastructure.Common;

internal static class HttpClientNames
{
    public const string Thumbnails = "SilverScreen.Thumbnails";
    public const string ReturnYouTubeDislike = "SilverScreen.ReturnYouTubeDislike";
    public const string SponsorBlock = "SilverScreen.SponsorBlock";
    public const string Subtitles = "SilverScreen.Subtitles";
}

/// <summary>
///     Registers HTTP/2-capable named <see cref="HttpClient" /> instances backed by tuned
///     <see cref="SocketsHttpHandler" /> pools via <see cref="IHttpClientFactory" />.
/// </summary>
public static class HttpClientServiceCollectionExtensions
{
    public static IServiceCollection AddSilverScreenHttpClients(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddTunedHttpClient(services, HttpClientNames.Thumbnails, ThumbnailCacheService.DefaultTimeout);
        AddTunedHttpClient(services, HttpClientNames.ReturnYouTubeDislike, ReturnYouTubeDislikeService.DefaultTimeout);
        AddTunedHttpClient(services, HttpClientNames.SponsorBlock, SponsorBlockService.DefaultTimeout);
        AddTunedHttpClient(services, HttpClientNames.Subtitles, YouTubeRichSubtitleService.DefaultTimeout);

        return services;
    }

    private static void AddTunedHttpClient(IServiceCollection services, string name, TimeSpan timeout)
    {
        services.AddHttpClient(name, client =>
            {
                client.Timeout = timeout;
                client.DefaultRequestVersion = HttpVersion.Version20;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            })
            .ConfigurePrimaryHttpMessageHandler(CreateSocketsHttpHandler)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
    }

    private static SocketsHttpHandler CreateSocketsHttpHandler()
    {
        return new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 12,
            EnableMultipleHttp2Connections = true,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ResponseDrainTimeout = TimeSpan.FromSeconds(2),
            AutomaticDecompression = DecompressionMethods.All
        };
    }
}