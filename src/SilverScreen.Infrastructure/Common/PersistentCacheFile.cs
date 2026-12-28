using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;

namespace SilverScreen.Infrastructure.Common;

/// <summary>
///     Provides XDG cache file path resolution, session-hash keys, and atomic JSON persistence for disk-backed caches.
/// </summary>
internal static class PersistentCacheFile
{
    private static readonly ILogger Logger = Log.ForContext(typeof(PersistentCacheFile));

    public static string? TryGetActiveSessionHash(ISessionService sessionService)
    {
        return SessionGate.TryGetActiveManualCookies(sessionService, out var cookies) &&
               cookies is { Format: SessionCookieFormat.NetscapeCookiesText }
            ? HashSessionCookies(cookies.Content)
            : null;
    }

    public static string HashSessionCookies(string cookieContent)
    {
        return ComputeSha256Hex(cookieContent, true);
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

    public static string GetCacheFilePath(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        return Path.Combine(ApplicationPaths.CacheAppDirectory, fileName);
    }

    public static T? Read<T>(string filePath, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            return AtomicJsonFile.Read(filePath, typeInfo);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to read persistent cache file {CacheFilePath}", filePath);
            return null;
        }
    }

    public static void WriteAtomically<T>(string filePath, T value, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            AtomicJsonFile.Write(filePath, value, typeInfo);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to write persistent cache file {CacheFilePath}", filePath);
        }
    }

    public static void Delete(string filePath)
    {
        AtomicJsonFile.TryDelete(filePath);
    }
}