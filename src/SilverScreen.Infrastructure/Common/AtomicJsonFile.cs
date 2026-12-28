using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace SilverScreen.Infrastructure.Common;

/// <summary>Atomic file writes, sequential JSON reads, and best-effort file deletion.</summary>
internal static class AtomicJsonFile
{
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
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize,
                       FileOptions.WriteThrough))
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
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.SequentialScan);
        return JsonSerializer.Deserialize(stream, typeInfo);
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