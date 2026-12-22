using System.Net;

namespace SilverScreen.Infrastructure.Common;

/// <summary>Creates the common resilient HTTP handler used by infrastructure services.</summary>
internal static class DefaultHttpClientFactory
{
    public static HttpClient Create(
        TimeSpan timeout,
        int maxConnectionsPerServer = 8,
        TimeSpan? responseDrainTimeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = maxConnectionsPerServer,
            EnableMultipleHttp2Connections = true,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            AutomaticDecompression = DecompressionMethods.All
        };
        if (responseDrainTimeout is { } drainTimeout)
            handler.ResponseDrainTimeout = drainTimeout;

        return new HttpClient(handler, true)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }
}