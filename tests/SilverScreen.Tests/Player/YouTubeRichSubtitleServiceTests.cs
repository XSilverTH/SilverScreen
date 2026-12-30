using System.Net;
using System.Text;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class YouTubeRichSubtitleServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "silverscreen-tests",
        $"rich-subs-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData(
        "https://www.youtube.com/api/timedtext?v=dQw4w9WgXcQ&lang=en&fmt=vtt",
        "https://www.youtube.com/api/timedtext?v=dQw4w9WgXcQ&lang=en&fmt=srv3")]
    [InlineData(
        "https://www.youtube.com/api/timedtext?v=abc&signature=A%2FB%3DC&expire=12345&fmt=vtt",
        "https://www.youtube.com/api/timedtext?v=abc&signature=A%2FB%3DC&expire=12345&fmt=srv3")]
    [InlineData(
        "https://m.youtube.com/api/timedtext?v=abc&lang=ja",
        "https://m.youtube.com/api/timedtext?v=abc&lang=ja&fmt=srv3")]
    public void TryBuildSrv3Url_RewritesYouTubeTimedTextUrls(string input, string expected)
    {
        Assert.True(YouTubeRichSubtitleService.TryBuildSrv3Url(input, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("https://cdn.example.com/en.vtt")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/api/timedtext?v=abc&kind=asr&lang=en&fmt=vtt")]
    [InlineData("/local/file.vtt")]
    [InlineData("")]
    public void TryBuildSrv3Url_RejectsNonTimedTextUrls(string input)
    {
        Assert.False(YouTubeRichSubtitleService.TryBuildSrv3Url(input, out _));
    }

    [Fact]
    public async Task PrepareAsync_ConvertsRichSrv3ToAssTempFile()
    {
        const string srv3Xml = """
                               <?xml version="1.0" encoding="utf-8" ?>
                               <timedtext format="3">
                                 <head>
                                   <pen id="0" />
                                   <pen id="1" fc="#802030" fo="254" bo="0" et="3" ec="#000000" />
                                   <pen id="2" fc="#FFFFFF" fo="254" bc="#080808" bo="192" />
                                   <wp id="0" ap="7" ah="50" av="100" />
                                   <wp id="1" ap="0" ah="10" av="8" />
                                   <ws id="0" />
                                 </head>
                                 <body>
                                   <p t="1000" d="3000" wp="1" ws="0"><s p="1">hm.... what is that</s></p>
                                   <p t="1000" d="3000" wp="0" ws="0"><s p="2">It doesn't seem like what I was expecting</s></p>
                                 </body>
                               </timedtext>
                               """;

        string? requestedUri = null;
        string? requestedUserAgent = null;
        var factory = new SingleClientFactory((request, _) =>
        {
            requestedUri = request.RequestUri?.AbsoluteUri;
            requestedUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(srv3Xml, Encoding.UTF8, "application/xml")
            });
        });

        var service = new YouTubeRichSubtitleService(factory, _tempDir);
        var sub = new MpvExternalSubtitle(
            "https://www.youtube.com/api/timedtext?v=test123&lang=en&fmt=vtt",
            "en",
            "English",
            true);

        var prepared = await service.PrepareAsync(sub, "SilverScreenTest/1.0");

        Assert.Equal("https://www.youtube.com/api/timedtext?v=test123&lang=en&fmt=srv3", requestedUri);
        Assert.Equal("SilverScreenTest/1.0", requestedUserAgent);
        Assert.NotNull(prepared.TempFilePath);
        Assert.Equal(prepared.TempFilePath, prepared.SourceUri);
        Assert.EndsWith(".ass", prepared.TempFilePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(prepared.TempFilePath));

        var ass = await File.ReadAllTextAsync(prepared.TempFilePath);
        Assert.Contains("[Script Info]", ass);
        Assert.Contains("[Events]", ass);
        Assert.Contains("hm.... what is that", ass);
        Assert.Contains("It doesn't seem like what I was expecting", ass);
        Assert.Contains(@"\pos(", ass);
        Assert.Contains(@"\c&H302080&", ass);
    }

    [Fact]
    public async Task PrepareAsync_HandlesRubyAnnotationsWithoutGuiToolkit()
    {
        const string rubySrv3 = """
                                <?xml version="1.0" encoding="utf-8" ?>
                                <timedtext format="3">
                                  <head>
                                    <pen id="0" />
                                    <pen id="1" rb="1" />
                                    <pen id="2" rb="2" />
                                    <pen id="3" rb="4" />
                                    <wp id="0" ap="7" ah="50" av="95" />
                                    <ws id="0" />
                                  </head>
                                  <body>
                                    <p t="500" d="2500" wp="0" ws="0">
                                      <s p="1">漢字</s><s p="2">(</s><s p="3">かんじ</s><s p="2">)</s>
                                    </p>
                                  </body>
                                </timedtext>
                                """;

        var factory = new SingleClientFactory((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(rubySrv3, Encoding.UTF8, "application/xml")
            }));

        var service = new YouTubeRichSubtitleService(factory, _tempDir);
        var sub = new MpvExternalSubtitle(
            "https://www.youtube.com/api/timedtext?v=ruby123&lang=ja&fmt=vtt",
            "ja",
            "Japanese",
            true);

        var prepared = await service.PrepareAsync(sub);

        Assert.NotNull(prepared.TempFilePath);
        Assert.True(File.Exists(prepared.TempFilePath));
        var ass = await File.ReadAllTextAsync(prepared.TempFilePath);
        Assert.Contains("漢字", ass);
        Assert.Contains("かんじ", ass);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, "not xml at all")]
    [InlineData(HttpStatusCode.OK, "<timedtext format=\"3\"><head></head><body></body></timedtext>")]
    public async Task PrepareAsync_FallsBackToOriginalUrl_WhenFetchOrConversionFails(
        HttpStatusCode statusCode,
        string body)
    {
        var factory = new SingleClientFactory((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml")
            }));

        var service = new YouTubeRichSubtitleService(factory, _tempDir);
        const string originalUrl = "https://www.youtube.com/api/timedtext?v=fail&lang=en&fmt=vtt";
        var sub = new MpvExternalSubtitle(originalUrl, "en", "English", true);

        var prepared = await service.PrepareAsync(sub);

        Assert.Equal(originalUrl, prepared.SourceUri);
        Assert.Null(prepared.TempFilePath);
    }

    [Fact]
    public async Task PrepareAsync_SkipsHttpFetch_ForNonYouTubeSubtitles()
    {
        var called = false;
        var factory = new SingleClientFactory((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var service = new YouTubeRichSubtitleService(factory, _tempDir);
        const string externalUrl = "https://cdn.example.com/captions.vtt";
        var sub = new MpvExternalSubtitle(externalUrl, "en", "English", true);

        var prepared = await service.PrepareAsync(sub);

        Assert.False(called);
        Assert.Equal(externalUrl, prepared.SourceUri);
        Assert.Null(prepared.TempFilePath);
    }

    [Fact]
    public async Task PrepareAsync_SkipsSrv3Conversion_ForAutoGeneratedSubtitles()
    {
        var called = false;
        var factory = new SingleClientFactory((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var service = new YouTubeRichSubtitleService(factory, _tempDir);
        const string asrUrl = "https://www.youtube.com/api/timedtext?v=auto123&lang=en&fmt=vtt";
        var sub = new MpvExternalSubtitle(asrUrl, "en", "English (auto)", true, true);

        var prepared = await service.PrepareAsync(sub);

        Assert.False(called);
        Assert.Equal(asrUrl, prepared.SourceUri);
        Assert.Null(prepared.TempFilePath);
    }

    private sealed class SingleClientFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : IHttpClientFactory
    {
        private readonly HttpClient _client = new(new LambdaHandler(handler));

        public HttpClient CreateClient(string name)
        {
            return _client;
        }
    }

    private sealed class LambdaHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return handler(request, cancellationToken);
        }
    }
}