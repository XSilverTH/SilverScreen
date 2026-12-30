using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;

namespace SilverScreen.Infrastructure.Common;

/// <summary>Atomic file writes, sequential JSON reads, cache paths, and SHA-256 helpers.</summary>
internal static class AtomicJsonFile
{
    public static string GetCacheFilePath(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        return Path.Combine(ApplicationPaths.CacheAppDirectory, fileName);
    }

    public static string? TryGetActiveSessionHash(ISessionService sessionService)
    {
        return SessionGate.TryGetActiveManualCookies(sessionService, out var cookies) &&
               cookies is { Format: SessionCookieFormat.NetscapeCookiesText }
            ? ComputeSha256Hex(cookies.Content, true)
            : null;
    }

    public static string ComputeSha256Hex(string input, bool zeroBuffer = false, bool lowerCase = false)
    {
        Span<byte> hashBytes = stackalloc byte[SHA256.HashSizeInBytes];
        var maxByteCount = Encoding.UTF8.GetMaxByteCount(input.Length);
        if (maxByteCount <= 512)
        {
            Span<byte> buffer = stackalloc byte[512];
            var written = Encoding.UTF8.GetBytes(input, buffer);
            SHA256.HashData(buffer[..written], hashBytes);
            if (zeroBuffer)
                CryptographicOperations.ZeroMemory(buffer[..written]);
            return lowerCase ? Convert.ToHexStringLower(hashBytes) : Convert.ToHexString(hashBytes);
        }

        var rented = ArrayPool<byte>.Shared.Rent(maxByteCount);
        try
        {
            var written = Encoding.UTF8.GetBytes(input, rented);
            SHA256.HashData(rented.AsSpan(0, written), hashBytes);
            return lowerCase ? Convert.ToHexStringLower(hashBytes) : Convert.ToHexString(hashBytes);
        }
        finally
        {
            if (zeroBuffer)
                CryptographicOperations.ZeroMemory(rented.AsSpan(0, maxByteCount));
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static void Write<T>(string filePath, T value, JsonTypeInfo<T> typeInfo)
    {
        WriteRaw(filePath, stream => JsonSerializer.Serialize(stream, value, typeInfo));
    }

    public static void WriteRaw(string filePath, Action<FileStream> writeContent, int bufferSize = 4096)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temporaryPath = Path.Combine(
            directory ?? Directory.GetCurrentDirectory(),
            $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(
                       temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       bufferSize, FileOptions.WriteThrough))
            {
                writeContent(stream);
                stream.Flush(true);
            }

            File.Move(temporaryPath, filePath, true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    public static T? Read<T>(string filePath, JsonTypeInfo<T> typeInfo) where T : class
    {
        if (!File.Exists(filePath))
            return null;

        using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        return JsonSerializer.Deserialize(stream, typeInfo);
    }

    public static T? TryRead<T>(string filePath, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            return Read(filePath, typeInfo);
        }
        catch
        {
            return null;
        }
    }

    public static void TryWrite<T>(string filePath, T value, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            Write(filePath, value, typeInfo);
        }
        catch
        {
            // Best-effort cache persistence.
        }
    }

    public static void TryDelete(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}