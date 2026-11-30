using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace SilverScreen.Infrastructure.Common;

/// <summary>Writes source-generated JSON through a flushed temporary file before replacing its destination.</summary>
internal static class AtomicJsonFile
{
    public static void Write<T>(string filePath, T value, JsonTypeInfo<T> typeInfo)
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
                       4096,
                       FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, value, typeInfo);
                stream.Flush(true);
            }

            File.Move(temporaryPath, filePath, true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch
            {
                // A failed temp-file cleanup must not replace the original write failure.
            }
        }
    }
}
