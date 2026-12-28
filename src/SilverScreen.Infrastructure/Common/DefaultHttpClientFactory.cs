using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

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

    public static HttpClient Create(TimeSpan timeout)
    {
        return new HttpClient(SharedHandler, false)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    public static async Task<(HttpStatusCode StatusCode, T? Payload)> GetJsonAsync<T>(
        HttpClient httpClient,
        string requestUrl,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl)
        {
            Version = httpClient.DefaultRequestVersion,
            VersionPolicy = httpClient.DefaultVersionPolicy
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, default);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var payload = await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false);
        return (response.StatusCode, payload);
    }
}