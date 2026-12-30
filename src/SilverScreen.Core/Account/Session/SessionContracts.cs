using SilverScreen.Core.Common;

namespace SilverScreen.Core.Account.Session;

public enum SessionCookieFormat
{
    NetscapeCookiesText
}

public sealed record AccountSession(
    bool IsSignedIn,
    string? DisplayName = null,
    string? AvatarUrl = null,
    bool HasManualSession = false,
    SessionCookieFormat? CookieFormat = null)
{
    public static AccountSession SignedOut { get; } = new(false);
}

public sealed record ManualSessionCookies(SessionCookieFormat Format, string Content);

public interface ICookieFileProvider
{
    CookieFileLease? CreateCookieFile();
}

/// <summary>Best-effort handle to a temporary cookie file; disposal invokes the cleanup callback.</summary>
public sealed class CookieFileLease(string path, Action? onDisposed = null) : IDisposable
{
    private int _disposed;
    public string Path { get; } = path;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            onDisposed?.Invoke();
    }
}

/// <summary>Reports whether the desktop Secret Service could be reached.</summary>
public interface ISecretServiceAvailability
{
    bool IsAvailable { get; }
}

public interface ISessionService : ICookieFileProvider
{
    CookieFileLease? ICookieFileProvider.CreateCookieFile()
    {
        return AcquireCookieFileLease();
    }

    event EventHandler? SessionChanged;
    AccountSession GetCurrentSession();
    ManualSessionCookies? GetManualSessionCookies();
    void SetManualSession(string cookieContent, SessionCookieFormat format);

    Task SetManualSessionAsync(string cookieContent, SessionCookieFormat format)
    {
        return Task.Run(() => SetManualSession(cookieContent, format));
    }

    void ClearSession();

    Task ClearSessionAsync()
    {
        return Task.Run(ClearSession);
    }

    CookieFileLease? AcquireCookieFileLease();
}

public sealed class SessionPersistenceException : Exception
{
    public SessionPersistenceException() : base(RuntimeDependencyGuidance.SecretServiceUnavailable)
    {
    }

    public SessionPersistenceException(string? message) : base(message ??
                                                               RuntimeDependencyGuidance.SecretServiceUnavailable)
    {
    }

    public SessionPersistenceException(Exception? innerException) : base(
        RuntimeDependencyGuidance.SecretServiceUnavailable, innerException)
    {
    }

    public SessionPersistenceException(string? message, Exception? innerException) : base(
        message ?? RuntimeDependencyGuidance.SecretServiceUnavailable, innerException)
    {
    }
}