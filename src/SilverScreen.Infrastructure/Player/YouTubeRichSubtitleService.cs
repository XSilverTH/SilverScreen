using System.Drawing;
using System.Text;
using Serilog;
using SilverScreen.Infrastructure.Common;
using YTSubConverter.Shared;
using YTSubConverter.Shared.Formats;
using YTSubConverter.Shared.Formats.Ass;

namespace SilverScreen.Infrastructure.Player;

/// <summary>
///     Result of preparing an external subtitle for libmpv playback.
/// </summary>
/// <param name="SourceUri">URI or local file path to pass to mpv's <c>sub-add</c>.</param>
/// <param name="TempFilePath">Optional temporary file created by the preparer that the caller should delete on cleanup.</param>
public sealed record PreparedExternalSubtitle(string SourceUri, string? TempFilePath = null);

/// <summary>
///     Prepares external subtitle tracks before loading them into libmpv (for example, fetching
///     YouTube <c>srv3</c> timed-text XML and converting it into styled <c>.ass</c> subtitles).
/// </summary>
public interface IExternalSubtitlePreparer
{
    Task<PreparedExternalSubtitle> PrepareAsync(
        MpvExternalSubtitle subtitle,
        string? userAgent = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
///     Fetches YouTube <c>srv3</c> (YTT) subtitles and converts them to visually faithful <c>.ass</c>
///     files using <c>YTSubConverter.Shared</c>, falling back to the original subtitle URL on any failure.
/// </summary>
public sealed class YouTubeRichSubtitleService : IExternalSubtitlePreparer
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private static readonly ILogger Logger = Log.ForContext<YouTubeRichSubtitleService>();
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _tempDirectory;

    public YouTubeRichSubtitleService(IHttpClientFactory httpClientFactory, string? tempDirectory = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _tempDirectory = string.IsNullOrWhiteSpace(tempDirectory)
            ? Path.Combine(Path.GetTempPath(), "silverscreen-subtitles")
            : tempDirectory;
    }

    public async Task<PreparedExternalSubtitle> PrepareAsync(
        MpvExternalSubtitle subtitle,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subtitle);

        if (string.IsNullOrWhiteSpace(subtitle.Url) || !TryBuildSrv3Url(subtitle.Url, out var srv3Url))
            return new PreparedExternalSubtitle(subtitle.Url);

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientNames.Subtitles);
            using var request = new HttpRequestMessage(HttpMethod.Get, srv3Url);
            if (!string.IsNullOrWhiteSpace(userAgent))
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                Logger.Debug(
                    "YouTube srv3 subtitle fetch returned {StatusCode} for {Language}; falling back to original URL",
                    (int)response.StatusCode, subtitle.LanguageCode);
                return new PreparedExternalSubtitle(subtitle.Url);
            }

            await using var stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            var assContent = ConvertSrv3ToAss(stream);
            if (string.IsNullOrWhiteSpace(assContent))
            {
                Logger.Debug(
                    "YouTube srv3 subtitle for {Language} produced no cues; falling back to original URL",
                    subtitle.LanguageCode);
                return new PreparedExternalSubtitle(subtitle.Url);
            }

            Directory.CreateDirectory(_tempDirectory);
            var tempPath = Path.Combine(_tempDirectory, $"{Guid.NewGuid():N}.ass");
            await File.WriteAllTextAsync(tempPath, assContent, Utf8WithBom, cancellationToken).ConfigureAwait(false);
            return new PreparedExternalSubtitle(tempPath, tempPath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex,
                "Failed to fetch or convert YouTube srv3 subtitle for {Language}; falling back to original URL",
                subtitle.LanguageCode);
            return new PreparedExternalSubtitle(subtitle.Url);
        }
    }

    internal static bool TryBuildSrv3Url(string url, out string srv3Url)
    {
        srv3Url = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;

        if (!IsYouTubeHost(uri.Host) ||
            !uri.AbsolutePath.Equals("/api/timedtext", StringComparison.OrdinalIgnoreCase))
            return false;

        var fragmentIndex = url.IndexOf('#');
        var withoutFragment = fragmentIndex >= 0 ? url[..fragmentIndex] : url;
        var fragment = fragmentIndex >= 0 ? url[fragmentIndex..] : string.Empty;

        var queryIndex = withoutFragment.IndexOf('?');
        if (queryIndex < 0)
        {
            srv3Url = $"{withoutFragment}?fmt=srv3{fragment}";
            return true;
        }

        var basePart = withoutFragment[..queryIndex];
        var queryPart = withoutFragment[(queryIndex + 1)..];
        var parts = queryPart.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var replaced = false;

        for (var i = 0; i < parts.Length; i++)
        {
            var eqIndex = parts[i].IndexOf('=');
            var key = eqIndex >= 0 ? parts[i][..eqIndex] : parts[i];
            if (!key.Equals("fmt", StringComparison.OrdinalIgnoreCase))
                continue;

            parts[i] = "fmt=srv3";
            replaced = true;
        }

        var rebuiltQuery = replaced
            ? string.Join('&', parts)
            : parts.Length > 0
                ? $"{string.Join('&', parts)}&fmt=srv3"
                : "fmt=srv3";

        srv3Url = $"{basePart}?{rebuiltQuery}{fragment}";
        return true;
    }

    internal static string? ConvertSrv3ToAss(Stream srv3Stream)
    {
        ArgumentNullException.ThrowIfNull(srv3Stream);

        var yttDoc = new YttDocument(srv3Stream);
        if (yttDoc.Lines.Count == 0)
            return null;

        using var measurer = new ApproximateTextMeasurer();
        var assDoc = new VisualizingAssDocument(yttDoc, measurer);

        using var writer = new StringWriter();
        assDoc.Save(writer);
        var output = writer.ToString();
        return string.IsNullOrWhiteSpace(output) ? null : output;
    }

    private static bool IsYouTubeHost(string host)
    {
        return host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Lightweight, thread-safe text measurer used by <see cref="VisualizingAssDocument" /> when
    ///     computing relative positions for ruby/furigana annotations without requiring a GUI toolkit.
    /// </summary>
    private sealed class ApproximateTextMeasurer : ITextMeasurer
    {
        public SizeF Measure(string text, string font, float fontSize, bool bold, bool italic)
        {
            var height = Math.Max(1f, fontSize * 1.2f);
            if (string.IsNullOrEmpty(text))
                return new SizeF(0f, height);

            var width = 0f;
            foreach (var rune in text.EnumerateRunes())
            {
                width += EstimateRuneWidthFactor(rune) * fontSize;
            }

            if (bold)
                width *= 1.05f;

            return new SizeF(Math.Max(1f, width), height);
        }

        public void Dispose()
        {
        }

        private static float EstimateRuneWidthFactor(Rune rune)
        {
            var value = rune.Value;
            if (value == ' ')
                return 0.30f;

            // CJK, Hiragana, Katakana, Hangul, Fullwidth forms, and common emoji blocks.
            if ((value >= 0x1100 && value <= 0x11FF) ||
                (value >= 0x2E80 && value <= 0x9FFF) ||
                (value >= 0xAC00 && value <= 0xD7AF) ||
                (value >= 0xF900 && value <= 0xFAFF) ||
                (value >= 0xFE30 && value <= 0xFE6F) ||
                (value >= 0xFF00 && value <= 0xFF60) ||
                (value >= 0x1F000 && value <= 0x1FAFF) ||
                (value >= 0x20000 && value <= 0x2FA1F))
                return 1.00f;

            return value is '.' or ',' or ':' or ';' or '!' or '\'' or '`' or 'i' or 'l' or 'I' or '|'
                ? 0.28f
                : 0.55f;
        }
    }
}
