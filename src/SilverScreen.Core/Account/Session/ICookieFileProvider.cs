namespace SilverScreen.Core.Account.Session;

public interface ICookieFileProvider
{
    CookieFileLease? CreateCookieFile();
}

/// <summary>Best-effort handle to a temporary cookie file; disposal invokes the provider's secure wipe/cleanup callback.</summary>
public sealed class CookieFileLease(string path, Action? onDisposed = null) : IDisposable
{
    private int _disposed;

    public string Path { get; } = path;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        onDisposed?.Invoke();
    }
}
