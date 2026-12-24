using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SilverScreen.Core.Common;

/// <summary>
///     Configures the Linux glibc allocator to limit multi-thread arena fragmentation and
///     provides throttled helpers to return freed managed and native heap pages to the OS.
/// </summary>
public static partial class NativeMemoryTrimmer
{
    private const int MTrimThreshold = -1;
    private const int MMmapThreshold = -3;
    private const int MArenaMax = -8;
    private const int DefaultArenaMax = 2;
    private const int DefaultMmapThresholdBytes = 128 * 1024;
    private const int DefaultTrimThresholdBytes = 128 * 1024;
    private const long DefaultMinTrimIntervalMs = 2000;

    private static long _lastTrimTickMs;
    private static int _trimInFlight;

    /// <summary>
    ///     Tunes glibc malloc options early during startup before worker threads are spawned.
    ///     Respects explicit user environment overrides (MALLOC_ARENA_MAX, MALLOC_MMAP_THRESHOLD_, MALLOC_TRIM_THRESHOLD_).
    /// </summary>
    public static void ConfigureNativeAllocator()
    {
        if (!OperatingSystem.IsLinux())
            return;

        try
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MALLOC_ARENA_MAX")))
                _ = Mallopt(MArenaMax, DefaultArenaMax);

            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MALLOC_MMAP_THRESHOLD_")))
                _ = Mallopt(MMmapThreshold, DefaultMmapThresholdBytes);

            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MALLOC_TRIM_THRESHOLD_")))
                _ = Mallopt(MTrimThreshold, DefaultTrimThresholdBytes);
        }
        catch (EntryPointNotFoundException)
        {
            // Non-glibc libc (e.g., musl) does not expose mallopt.
        }
        catch (DllNotFoundException)
        {
        }
    }

    /// <summary>
    ///     Schedules an asynchronous background trim of native (and optionally managed) heaps,
    ///     never blocking the caller thread. Rapid calls are throttled unless <paramref name="force" /> is true.
    /// </summary>
    public static void RequestTrim(bool collectManaged = false, bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force)
        {
            var last = Volatile.Read(ref _lastTrimTickMs);
            if (last != 0 && now - last < DefaultMinTrimIntervalMs)
                return;
        }

        if (Interlocked.CompareExchange(ref _trimInFlight, 1, 0) != 0)
            return;

        Volatile.Write(ref _lastTrimTickMs, now);
        _ = Task.Run(() =>
        {
            try
            {
                TrimNow(collectManaged);
            }
            finally
            {
                Interlocked.Exchange(ref _trimInFlight, 0);
            }
        });
    }

    /// <summary>
    ///     Synchronously trims native heap pages and optionally collects the managed GC heap.
    ///     Uses non-blocking background GC by default to avoid UI-thread stalls.
    /// </summary>
    public static void TrimNow(bool collectManaged = false, bool blocking = false)
    {
        if (collectManaged)
        {
            if (blocking)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            }
            else
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
            }
        }

        if (!OperatingSystem.IsLinux())
            return;

        try
        {
            _ = MallocTrim(0);
        }
        catch (EntryPointNotFoundException)
        {
        }
        catch (DllNotFoundException)
        {
        }
    }

    [LibraryImport("libc", EntryPoint = "mallopt")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Mallopt(int param, int value);

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int MallocTrim(nuint pad);
}