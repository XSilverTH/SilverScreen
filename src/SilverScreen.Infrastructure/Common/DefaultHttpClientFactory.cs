using System.Net;

namespace SilverScreen.Infrastructure.Common;

/// <summary>
///     Creates HTTP/2-capable HTTP clients backed by a shared resilient connection pool to minimize idle socket/TLS
///     overhead.
/// </summary>
internal static class DefaultHttpClientFactory
{
    private static readonly SocketsHttpHandler SharedHandler = new()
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

    public static HttpClient Create(
        TimeSpan timeout,
        int maxConnectionsPerServer = 8,
        TimeSpan? responseDrainTimeout = null)
    {
        _ = maxConnectionsPerServer;
        _ = responseDrainTimeout;
        return new HttpClient(SharedHandler, false)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }
}