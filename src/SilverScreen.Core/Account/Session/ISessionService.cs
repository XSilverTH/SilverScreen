namespace SilverScreen.Core.Account.Session;

public interface ISessionService : ICookieFileProvider
{
    CookieFileLease? ICookieFileProvider.CreateCookieFile() => AcquireCookieFileLease();

    event EventHandler? SessionChanged;

    AccountSession GetCurrentSession();

    ManualSessionCookies? GetManualSessionCookies();
    void SetManualSession(string cookieContent, SessionCookieFormat format);

    Task SetManualSessionAsync(string cookieContent, SessionCookieFormat format) =>
        Task.Run(() => SetManualSession(cookieContent, format));

    void ClearSession();

    Task ClearSessionAsync() => Task.Run(ClearSession);

    CookieFileLease? AcquireCookieFileLease();
}

public sealed record ManualSessionCookies(SessionCookieFormat Format, string Content);
