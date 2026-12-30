using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Serilog;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Live;

namespace SilverScreen.Infrastructure.Player.Live;

/// <summary>
///     Lightweight loopback HTTP server that serves a synthetic live HLS DVR playlist (<c>.m3u8</c>)
///     backed by <see cref="YoutubeAPI.Clients.ILiveClient.GetMediaPlaylistAsync" />.
///     YouTube's default HLS playlist only lists the latest ~30 seconds, even when hours of DVR
///     segments are available via <c>/sq/{seq}/</c>. This relay expands the playlist window across
///     the full DVR range while mpv downloads all <c>.ts</c> media segments directly from YouTube.
/// </summary>
public sealed partial class LiveHlsDvrPlaylistServer : IDisposable
{
    private const long MaxDvrSegments = 14_400L;
    private static readonly TimeSpan DefaultDvrWindow = TimeSpan.FromHours(4);
    private static readonly TimeSpan MaxDvrWindow = TimeSpan.FromHours(12);
    private static readonly ILogger Logger = Log.ForContext<LiveHlsDvrPlaylistServer>();
    private readonly Task _acceptLoop;

    private readonly IYouTubeClientProvider _clientProvider;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _dvrWindow;
    private readonly SemaphoreSlim _fetchLock = new(1, 1);
    private readonly TcpListener _listener;
    private readonly Uri _upstreamPlaylistUrl;
    private readonly string? _userAgent;
    private long _cachedAtMs;

    private string? _cachedPlaylistBody;
    private bool _disposed;
    private long? _pinnedStartSeq;

    public LiveHlsDvrPlaylistServer(
        IYouTubeClientProvider clientProvider,
        Uri upstreamPlaylistUrl,
        string? userAgent,
        TimeSpan? maxDvrDuration = null)
    {
        _clientProvider = clientProvider ?? throw new ArgumentNullException(nameof(clientProvider));
        _upstreamPlaylistUrl = upstreamPlaylistUrl ?? throw new ArgumentNullException(nameof(upstreamPlaylistUrl));
        _userAgent = userAgent;

        var requested = maxDvrDuration is { TotalSeconds: > 60 } d ? d : DefaultDvrWindow;
        _dvrWindow = requested > MaxDvrWindow ? MaxDvrWindow : requested;

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        PlaylistUrl = $"http://127.0.0.1:{port}/live.m3u8";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string PlaylistUrl { get; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }

        try
        {
            _listener.Stop();
        }
        catch
        {
        }

        _cts.Dispose();
        _fetchLock.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "Live HLS DVR relay accept failed");
                continue;
            }

            _ = HandleClientAsync(client);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 10000;
                await using var stream = client.GetStream();

                // Read HTTP request headers until blank line.
                var buffer = new byte[2048];
                var totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), _cts.Token)
                        .ConfigureAwait(false);
                    if (n <= 0) break;
                    totalRead += n;
                    if (Encoding.ASCII.GetString(buffer, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal))
                        break;
                }

                var body = await GetPlaylistBodyAsync(_cts.Token).ConfigureAwait(false);
                if (body is null)
                {
                    var err = "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
                    await stream.WriteAsync(err, _cts.Token).ConfigureAwait(false);
                    return;
                }

                var bodyBytes = Encoding.UTF8.GetBytes(body);
                var header =
                    $"HTTP/1.1 200 OK\r\n" +
                    $"Content-Type: application/vnd.apple.mpegurl\r\n" +
                    $"Cache-Control: no-cache\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    $"Connection: close\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(header);
                await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "Live HLS DVR relay client handler error");
            }
        }
    }

    private async Task<string?> GetPlaylistBodyAsync(CancellationToken ct)
    {
        var now = Environment.TickCount64;
        if (_cachedPlaylistBody is not null && now - _cachedAtMs < 1500)
            return _cachedPlaylistBody;

        await _fetchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = Environment.TickCount64;
            if (_cachedPlaylistBody is not null && now - _cachedAtMs < 1500)
                return _cachedPlaylistBody;

            var client = _clientProvider.GetClient();
            var playlist = await client.Live
                .GetMediaPlaylistAsync(_upstreamPlaylistUrl, _userAgent, ct)
                .ConfigureAwait(false);

            if (playlist.Segments.Count == 0)
                return _cachedPlaylistBody;

            var synthesized = BuildExpandedDvrPlaylist(playlist);
            _cachedPlaylistBody = synthesized;
            _cachedAtMs = Environment.TickCount64;
            return synthesized;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to refresh upstream live HLS playlist");
            return _cachedPlaylistBody;
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    private string BuildExpandedDvrPlaylist(LiveMediaPlaylist playlist)
    {
        var lastSeg = playlist.Segments[^1];
        var segUrl = lastSeg.Url.AbsoluteUri;
        var sqMatch = SqRegex().Match(segUrl);

        var targetSec = Math.Max(1.0, playlist.TargetDuration.TotalSeconds);
        var segDur = lastSeg.Duration.TotalSeconds > 0.5 ? lastSeg.Duration.TotalSeconds : targetSec;
        var segDurStr = segDur.ToString("0.000", CultureInfo.InvariantCulture);

        // If segment URL doesn't carry /sq/{seq}/, pass through the upstream segments as-is.
        if (!sqMatch.Success || !long.TryParse(sqMatch.Groups[1].ValueSpan, out var headSeq))
            return BuildPassthroughPlaylist(playlist, targetSec);

        var dvrSegments = Math.Clamp(
            (long)Math.Floor(_dvrWindow.TotalSeconds / segDur),
            playlist.Segments.Count,
            MaxDvrSegments);
        var startSeq = _pinnedStartSeq ??= Math.Max(0L, headSeq - dvrSegments + 1);
        if (startSeq > headSeq)
            startSeq = headSeq;

        var prefix = segUrl.AsSpan(0, sqMatch.Groups[1].Index);
        var suffix = segUrl.AsSpan(sqMatch.Groups[1].Index + sqMatch.Groups[1].Length);

        var sb = new StringBuilder((int)Math.Min(16_000_000, (headSeq - startSeq + 1) * (segUrl.Length + 24)));
        sb.Append("#EXTM3U\n");
        sb.Append("#EXT-X-VERSION:3\n");
        sb.Append("#EXT-X-PLAYLIST-TYPE:EVENT\n");
        sb.Append("#EXT-X-TARGETDURATION:").Append((int)Math.Ceiling(targetSec)).Append('\n');
        sb.Append("#EXT-X-MEDIA-SEQUENCE:").Append(startSeq).Append('\n');
        // Start playback ~15s behind the live edge for buttery-smooth zero-stall buffering.
        var startOffset = -Math.Max(12.0, segDur * 3.0);
        sb.Append("#EXT-X-START:TIME-OFFSET=").Append(startOffset.ToString("0.0", CultureInfo.InvariantCulture))
            .Append(",PRECISE=YES\n");

        // Emit historical DVR segments up to the first upstream segment.
        var firstUpstreamSeq = playlist.Segments[0].Sequence;
        for (var seq = startSeq; seq < firstUpstreamSeq; seq++)
        {
            sb.Append("#EXTINF:").Append(segDurStr).Append(",\n");
            sb.Append(prefix).Append(seq).Append(suffix).Append('\n');
        }

        // Emit the exact latest upstream segments with their real durations/discontinuities.
        foreach (var seg in playlist.Segments)
        {
            if (seg.IsDiscontinuity)
                sb.Append("#EXT-X-DISCONTINUITY\n");
            sb.Append("#EXTINF:").Append(seg.Duration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture))
                .Append(",\n");
            sb.Append(seg.Url.AbsoluteUri).Append('\n');
        }

        if (playlist.IsEnded)
            sb.Append("#EXT-X-ENDLIST\n");

        return sb.ToString();
    }

    private static string BuildPassthroughPlaylist(LiveMediaPlaylist playlist, double targetSec)
    {
        var sb = new StringBuilder(4096);
        sb.Append("#EXTM3U\n");
        sb.Append("#EXT-X-VERSION:3\n");
        sb.Append("#EXT-X-TARGETDURATION:").Append((int)Math.Ceiling(targetSec)).Append('\n');
        sb.Append("#EXT-X-MEDIA-SEQUENCE:").Append(playlist.MediaSequence).Append('\n');
        foreach (var seg in playlist.Segments)
        {
            if (seg.IsDiscontinuity)
                sb.Append("#EXT-X-DISCONTINUITY\n");
            sb.Append("#EXTINF:").Append(seg.Duration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture))
                .Append(",\n");
            sb.Append(seg.Url.AbsoluteUri).Append('\n');
        }

        if (playlist.IsEnded)
            sb.Append("#EXT-X-ENDLIST\n");
        return sb.ToString();
    }

    [GeneratedRegex(@"/sq/(\d+)/", RegexOptions.CultureInvariant)]
    private static partial Regex SqRegex();
}