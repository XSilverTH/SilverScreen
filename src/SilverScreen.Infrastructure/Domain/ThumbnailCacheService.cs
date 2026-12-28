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

    private static readonly HashSet<string> SafeExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"
    ];

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _disposeHttpClient;
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entryLookup = new(PathComparer);
    private readonly HttpClient _httpClient;
    private readonly SingleflightGroup<string, ThumbnailResult?> _inFlightDownloads = new(PathComparer);
    private readonly Lock _initLock = new();
    private readonly Lock _lock = new();
    private readonly LinkedList<CacheEntry> _lruEntries = new();
    private readonly long _maxDownloadBytes;
    private readonly int _maxFileCount;
    private readonly SemaphoreSlim _prefetchConcurrency = new(MaxConcurrentPrefetches, MaxConcurrentPrefetches);
    private volatile bool _disposed;
    private volatile bool _initialized;

    public ThumbnailCacheService(IHttpClientFactory httpClientFactory)
        : this(
            (httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory)))
                .CreateClient(HttpClientNames.Thumbnails),
            GetDefaultCacheDirectory(),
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

        if (maxDownloadBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDownloadBytes),
                "Maximum thumbnail download size must be positive.");
        if (maxFileCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFileCount),
                "Maximum thumbnail cache count must be positive.");

        _httpClient = httpClient;
        CacheDirectory = cacheDirectory;
        _maxDownloadBytes = maxDownloadBytes;
        _maxFileCount = maxFileCount;
        _disposeHttpClient = disposeHttpClient;
    }

    private string CacheDirectory { get; }

    internal int CachedFileCount
    {
        get
        {
            EnsureInitialized();
            lock (_lock)
            {
                return _entryLookup.Count;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _prefetchConcurrency.Dispose();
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

        PrefetchCoreAsync(thumbnailUrls, token).FireAndForget(Logger);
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
            Logger.Debug("Thumbnail cache hit");
            return new ThumbnailResult(cachePath, true);
        }

        return await _inFlightDownloads.RunAsync(
            cachePath,
            () => DownloadAndCacheAsync(uri, cachePath, _disposeCts.Token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Initializes the disk cache index on a background thread so the first thumbnail hit never stalls.</summary>
    public void Warmup()
    {
        if (_disposed || _initialized)
            return;
        Task.Run(EnsureInitialized).FireAndForget(Logger);
    }

    private async Task PrefetchCoreAsync(IReadOnlyList<string> thumbnailUrls, CancellationToken cancellationToken)
    {
        var tasks = new List<Task>(thumbnailUrls.Count);
        foreach (var url in thumbnailUrls)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(url))
                continue;
            tasks.Add(PrefetchSingleAsync(url, cancellationToken));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task PrefetchSingleAsync(string url, CancellationToken cancellationToken)
    {
        var acquired = false;
        try
        {
            if (_disposed || cancellationToken.IsCancellationRequested) return;
            await _prefetchConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (_disposed || cancellationToken.IsCancellationRequested) return;
            _ = await GetThumbnailAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Thumbnail prefetch failed");
        }
        finally
        {
            if (acquired)
                try
                {
                    _prefetchConcurrency.Release();
                }
                catch (ObjectDisposedException)
                {
                }
        }
    }

    private async Task<ThumbnailResult?> DownloadAndCacheAsync(
        Uri uri,
        string cachePath,
        CancellationToken cancellationToken)
    {
        if (File.Exists(cachePath))
        {
            RecordAccess(cachePath, false);
            Logger.Debug("Thumbnail cache hit");
            return new ThumbnailResult(cachePath, true);
        }

        Directory.CreateDirectory(CacheDirectory);
        var temporaryPath = Path.Combine(CacheDirectory, $"{Path.GetFileName(cachePath)}.{Guid.NewGuid():N}.tmp");

        var downloadCompleted = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri)
            {
                Version = _httpClient.DefaultRequestVersion,
                VersionPolicy = _httpClient.DefaultVersionPolicy
            };
            request.Headers.TryAddWithoutValidation("Accept", "image/webp,image/png,image/jpeg,*/*;q=0.8");
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
                return null;

            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > _maxDownloadBytes)
                return null;

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var target = File.Create(temporaryPath);
            if (!await CopyWithLimitAsync(source, target, _maxDownloadBytes, cancellationToken).ConfigureAwait(false))
                return null;

            downloadCompleted = true;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            Logger.Warning(ex, "Failed to download thumbnail");
            return null;
        }
        finally
        {
            if (!downloadCompleted)
                AtomicJsonFile.TryDelete(temporaryPath);
        }

        try
        {
            if (File.Exists(cachePath))
            {
                AtomicJsonFile.TryDelete(temporaryPath);
                RecordAccess(cachePath, false);
                return new ThumbnailResult(cachePath, true);
            }

            File.Move(temporaryPath, cachePath);
            RecordAccess(cachePath, true);
            return new ThumbnailResult(cachePath, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AtomicJsonFile.TryDelete(temporaryPath);
            if (File.Exists(cachePath))
            {
                RecordAccess(cachePath, false);
                return new ThumbnailResult(cachePath, true);
            }

            Logger.Warning(ex, "Failed to cache thumbnail");
            return null;
        }
    }

    private static string GetDefaultCacheDirectory()
    {
        return Path.Combine(ApplicationPaths.CacheAppDirectory, "thumbnails");
    }

    private string GetCachePath(Uri uri)
    {
        return Path.Combine(CacheDirectory,
            $"{PersistentCacheFile.ComputeSha256Hex(uri.AbsoluteUri, lowerCase: true)}{GetSafeExtension(uri)}");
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

    private static string GetSafeExtension(Uri uri)
    {
        var extension = Path.GetExtension(uri.AbsolutePath);
        return SafeExtensions.Contains(extension) ? extension.ToLowerInvariant() : ".img";
    }

    private static async Task<bool> CopyWithLimitAsync(Stream source, Stream target, long maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long totalBytes = 0;
            while (true)
            {
                var bytesRead = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (bytesRead == 0)
                    return true;

                totalBytes += bytesRead;
                if (totalBytes > maxBytes)
                    return false;

                await target.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void EnsureInitialized()
    {
        if (_initialized)
            return;

        Exception? initException = null;
        List<string>? filesToDelete = null;

        lock (_initLock)
        {
            if (_initialized)
                return;

            List<CacheEntry>? entriesToAdd = null;
            if (Directory.Exists(CacheDirectory))
                try
                {
                    var tmpCutoff = DateTime.UtcNow.AddMinutes(-5);
                    var entries = new List<CacheEntry>();
                    foreach (var fileInfo in new DirectoryInfo(CacheDirectory).EnumerateFiles())
                        try
                        {
                            if (fileInfo.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                            {
                                if (fileInfo.LastWriteTimeUtc < tmpCutoff)
                                    (filesToDelete ??= []).Add(fileInfo.FullName);
                                continue;
                            }

                            entries.Add(new CacheEntry(fileInfo.FullName, fileInfo.LastWriteTimeUtc));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }

                    entries.Sort(static (a, b) => a.LastTouchedUtc.CompareTo(b.LastTouchedUtc));

                    var excessCount = entries.Count - _maxFileCount;
                    if (excessCount > 0)
                    {
                        filesToDelete ??= [];
                        for (var i = 0; i < excessCount; i++)
                            filesToDelete.Add(entries[i].Path);
                        entriesToAdd = entries.GetRange(excessCount, entries.Count - excessCount);
                    }
                    else
                    {
                        entriesToAdd = entries;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                               or DirectoryNotFoundException)
                {
                    initException = ex;
                }

            if (entriesToAdd is { Count: > 0 })
                lock (_lock)
                {
                    foreach (var entry in entriesToAdd)
                        if (!_entryLookup.ContainsKey(entry.Path))
                            _entryLookup[entry.Path] = _lruEntries.AddLast(entry);
                }

            _initialized = true;
        }

        if (initException is not null)
            Logger.Warning(initException, "Failed to initialize thumbnail cache index from disk");

        if (filesToDelete is not null)
            foreach (var file in filesToDelete)
                AtomicJsonFile.TryDelete(file);
    }

    private void RecordAccess(string cachePath, bool isNewEntry)
    {
        EnsureInitialized();
        List<string>? filesToDelete = null;
        var shouldTouchDisk = false;
        var now = DateTime.UtcNow;

        lock (_lock)
        {
            if (_entryLookup.TryGetValue(cachePath, out var node))
            {
                if (isNewEntry)
                {
                    node.Value.LastTouchedUtc = now;
                }
                else if (now - node.Value.LastTouchedUtc >= TouchDebounceInterval)
                {
                    node.Value.LastTouchedUtc = now;
                    shouldTouchDisk = true;
                }

                if (node != _lruEntries.Last)
                {
                    _lruEntries.Remove(node);
                    _lruEntries.AddLast(node);
                }
            }
            else
            {
                _entryLookup[cachePath] = _lruEntries.AddLast(new CacheEntry(cachePath, now));
                if (!isNewEntry)
                    shouldTouchDisk = true;
            }

            while (_lruEntries.Count > _maxFileCount && _lruEntries.First is { } oldest)
            {
                _lruEntries.RemoveFirst();
                _entryLookup.Remove(oldest.Value.Path);
                (filesToDelete ??= []).Add(oldest.Value.Path);
            }
        }

        if (shouldTouchDisk)
            Task.Run(() => TouchCacheFile(cachePath)).FireAndForget(Logger);

        if (filesToDelete is not null)
            foreach (var file in filesToDelete)
                AtomicJsonFile.TryDelete(file);
    }

    private static void TouchCacheFile(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class CacheEntry(string path, DateTime lastTouchedUtc)
    {
        public string Path { get; } = path;
        public DateTime LastTouchedUtc { get; set; } = lastTouchedUtc;
    }
}