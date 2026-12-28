using System.Net;
using System.Text;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Infrastructure.Browsing.Channel;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI;

namespace SilverScreen.Tests.Browsing.Channel;

public sealed class YoutubeApiChannelBylineTests
{
    [Fact]
    public async Task GetChannelAsync_KeepsTheNameThatBelongsToEachVideoChannelUrl()
    {
        const string clipsUrl = "https://www.youtube.com/channel/UCFLFc8Lpbwt4jPtY1_Ai5yA";
        using var http = new HttpClient(new ChannelHandler());
        using var client = new YouTubeClient(http);
        var service = new YoutubeApiChannelService(new ClientProvider(client));

        var page = await service.GetChannelAsync(clipsUrl, "LMG Clips", ChannelVideoSort.Newest, null, 10,
            CancellationToken.None);

        Assert.Collection(page.Videos,
            clips => Assert.Equal(("LMG Clips", clipsUrl), (clips.DisplayChannelName, clips.ChannelUrl)),
            live => Assert.Equal(("LMG Live", "https://www.youtube.com/channel/UC1234567890123456789012"),
                (live.DisplayChannelName, live.ChannelUrl)));
    }

    private sealed class ClientProvider(YouTubeClient client) : IYouTubeClientProvider
    {
        public YouTubeClient GetClient()
        {
            return client;
        }

        public YouTubeClient GetAuthenticatedClient()
        {
            return client;
        }
    }

    private sealed class ChannelHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            const string bootstrap =
                """<html>"INNERTUBE_API_KEY":"test-key","INNERTUBE_CONTEXT_CLIENT_VERSION":"2.20260828.01.00"</html>""";
            const string browse = """
                                  {
                                    "header": {"pageHeaderRenderer": {"pageTitle": "LMG Clips"}},
                                    "metadata": {"channelMetadataRenderer": {"externalId": "UCFLFc8Lpbwt4jPtY1_Ai5yA"}},
                                    "contents": [
                                      {"videoRenderer": {"videoId": "testVideo01", "title": {"simpleText": "Clip"}}},
                                      {"videoRenderer": {"videoId": "testVideo02", "title": {"simpleText": "Broadcast"},
                                        "ownerText": {"runs": [{"text": "LMG Live", "navigationEndpoint": {
                                          "browseEndpoint": {"browseId": "UC1234567890123456789012"}
                                        }}]}
                                      }}
                                    ]
                                  }
                                  """;
            var content = (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/") => new StringContent(bootstrap, Encoding.UTF8, "text/html"),
                ("POST", "/youtubei/v1/browse") => new StringContent(browse, Encoding.UTF8, "application/json"),
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}