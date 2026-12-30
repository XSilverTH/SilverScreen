using System.Buffers;
using System.Net;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Infrastructure.Domain;

public sealed class ThumbnailCacheService : IThumbnailService, IDisposable
{
    private const long DefaultMaxDownloadBytes = 3 * 1024 * 1024;
    private const int DefaultMaxFileCount = 600;
    private const int MaxConcurrentPrefetches = 4;
    private static readonly TimeSpan TouchDebounceInterval = TimeSpan.FromHours(1);
    private static readonly ILogger Logger = Log.ForContext<ThumbnailCacheService>();
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _disposeHttpClient;
    private readonly HttpClient _httpClient;
    private readonly SingleflightGroup<string, ThumbnailResult?> _inFlightDownloads = new(StringComparer.Ordinal);
    private readonly Lock _initLock = new();
    private readonly BoundedLruCache<string, DateTime> _lru;
    private readonly long _maxDownloadBytes;
    private readonly int _maxFileCount;
    private volatile bool _disposed;
    private volatile bool _initialized;

    public ThumbnailCacheService(IHttpClientFactory httpClientFactory)
        : this((httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory)))
            .CreateClient(HttpClientNames.Thumbnails),
            Path.Combine(ApplicationPaths.CacheAppDirectory, "thumbnails"),
            disposeHttpClient: true)
    {
    }

    public ThumbnailCacheService(
        HttpClient httpClient,
        string cacheDirectory,
        long maxDownloadBytes = DefaultMaxDownloadBytes,
        int maxFileCount = DefaultMaxFileCount,
        bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxDownloadBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxFileCount, 0);

        _httpClient = httpClient;
        CacheDirectory = cacheDirectory;
        _maxDownloadBytes = maxDownloadBytes;
        _maxFileCount = maxFileCount;
        _disposeHttpClient = disposeHttpClient;
        _lru = new BoundedLruCache<string, DateTime>(maxFileCount, StringComparer.Ordinal,
            onEvict: static (path, _) => AtomicJsonFile.TryDelete(path));
    }

    private string CacheDirectory { get; }

    internal int CachedFileCount
    {
        get
        {
            EnsureInitialized();
            return _lru.Count;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        if (_disposeHttpClient) _httpClient.Dispose();
    }

    public void Prefetch(IReadOnlyList<string> thumbnailUrls)
    {
        if (_disposed || thumbnailUrls is null || thumbnailUrls.Count == 0)
            return;

        CancellationToken token;
        try
        {
            token = _disposeCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        Parallel.ForEachAsync(
            thumbnailUrls.Where(static u => !string.IsNullOrWhiteSpace(u)),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentPrefetches, CancellationToken = token },
            async (url, ct) =>
            {
                try
                {
                    _ = await GetThumbnailAsync(url, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Debug(ex, "Thumbnail prefetch failed");
                }
            }).FireAndForget(Logger);
    }

    public async Task<ThumbnailResult?> GetThumbnailAsync(VideoSummary video,
        CancellationToken cancellationToken = default)
    {
        return video.IsShort
            ? null
            : await GetThumbnailAsync(video.ThumbnailUrl, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ThumbnailResult?> GetThumbnailAsync(string thumbnailUrl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryCreateHttpUri(thumbnailUrl, out var uri))
            return null;

        EnsureInitialized();
        var cachePath = GetCachePath(uri);
        if (File.Exists(cachePath))
        {
            RecordAccess(cachePath, false);
            return new ThumbnailResult(cachePath, true);
        }

        return await _inFlightDownloads.RunAsync(
            cachePath,
            () => DownloadAndCacheAsync(uri, cachePath, _disposeCts.Token),
            cancellationToken).ConfigureAwait(false);
    }

    public void Warmup()
    {
        if (!_disposed && !_initialized)
            Task.Run(EnsureInitialized).FireAndForget(Logger);
    }

    private async Task<ThumbnailResult?> DownloadAndCacheAsync(Uri uri, string cachePath, CancellationToken ct)
    {
        if (File.Exists(cachePath))
        {
            RecordAccess(cachePath, false);
            return new ThumbnailResult(cachePath, true);
        }

        Directory.CreateDirectory(CacheDirectory);
        var tempPath = Path.Combine(CacheDirectory, $"{Path.GetFileName(cachePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri)
            {
                Version = _httpClient.DefaultRequestVersion,
                VersionPolicy = _httpClient.DefaultVersionPolicy
            };
            request.Headers.TryAddWithoutValidation("Accept", "image/webp,image/png,image/jpeg,*/*;q=0.8");
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices ||
                response.Content.Headers.ContentLength > _maxDownloadBytes)
                return null;

            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = File.Create(tempPath))
            {
                if (!await CopyWithLimitAsync(source, target, _maxDownloadBytes, ct).ConfigureAwait(false))
                    return null;
            }

            File.Move(tempPath, cachePath, true);
            RecordAccess(cachePath, true);
            return new ThumbnailResult(cachePath, false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            Logger.Warning(ex, "Failed to download/cache thumbnail");
            return File.Exists(cachePath) ? new ThumbnailResult(cachePath, true) : null;
        }
        finally
        {
            AtomicJsonFile.TryDelete(tempPath);
        }
    }

    private string GetCachePath(Uri uri)
    {
        var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        var safeExt = ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" ? ext : ".img";
        return Path.Combine(CacheDirectory,
            $"{AtomicJsonFile.ComputeSha256Hex(uri.AbsoluteUri, lowerCase: true)}{safeExt}");
    }

    private static bool TryCreateHttpUri(string thumbnailUrl, out Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(thumbnailUrl) && thumbnailUrl.StartsWith("//", StringComparison.Ordinal))
            thumbnailUrl = $"https:{thumbnailUrl}";

        if (YouTubeUrlParser.TryCreateHttpUri(thumbnailUrl, out var parsed))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    private static async Task<bool> CopyWithLimitAsync(Stream source, Stream target, long maxBytes,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long totalBytes = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) return true;
                totalBytes += read;
                if (totalBytes > maxBytes) return false;
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;

        List<string>? filesToDelete = null;
        lock (_initLock)
        {
            if (_initialized) return;
            if (Directory.Exists(CacheDirectory))
                try
                {
                    var tmpCutoff = DateTime.UtcNow.AddMinutes(-5);
                    var entries = new List<(string Path, DateTime LastWriteUtc)>();
                    foreach (var fileInfo in new DirectoryInfo(CacheDirectory).EnumerateFiles())
                        try
                        {
                            if (fileInfo.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                            {
                                if (fileInfo.LastWriteTimeUtc < tmpCutoff)
                                    (filesToDelete ??= []).Add(fileInfo.FullName);
                                continue;
                            }

                            entries.Add((fileInfo.FullName, fileInfo.LastWriteTimeUtc));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }

                    entries.Sort(static (a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
                    var excess = entries.Count - _maxFileCount;
                    for (var i = 0; i < excess; i++)
                        (filesToDelete ??= []).Add(entries[i].Path);
                    for (var i = Math.Max(0, excess); i < entries.Count; i++)
                        _lru.Set(entries[i].Path, entries[i].LastWriteUtc);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                               or DirectoryNotFoundException)
                {
                    Logger.Warning(ex, "Failed to initialize thumbnail cache index from disk");
                }

            _initialized = true;
        }

        if (filesToDelete is not null)
            foreach (var file in filesToDelete)
                AtomicJsonFile.TryDelete(file);
    }

    private void RecordAccess(string cachePath, bool isNewEntry)
    {
        EnsureInitialized();
        var now = DateTime.UtcNow;
        var shouldTouchDisk = false;

        if (_lru.TryGetValue(cachePath, out var lastTouched))
        {
            if (isNewEntry || now - lastTouched >= TouchDebounceInterval)
            {
                _lru.Set(cachePath, now);
                shouldTouchDisk = !isNewEntry;
            }
        }
        else
        {
            _lru.Set(cachePath, now);
            shouldTouchDisk = !isNewEntry;
        }

        if (shouldTouchDisk)
            Task.Run(() =>
            {
                try
                {
                    File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }).FireAndForget(Logger);
    }
}