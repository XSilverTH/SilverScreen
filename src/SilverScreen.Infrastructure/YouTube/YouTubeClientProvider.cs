using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;
using YoutubeAPI;
using YoutubeAPI.Exceptions;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>Provides YoutubeAPI clients configured for the current SilverScreen session.</summary>
public interface IYouTubeClientProvider
{
    YouTubeClient GetClient();

    YouTubeClient GetAuthenticatedClient();
}

/// <summary>
///     Creates and caches the active YoutubeAPI client by language + session-cookie SHA256 hash.
///     Switching sessions immediately replaces and disposes the previous client.
/// </summary>
public sealed class YouTubeClientProvider : IYouTubeClientProvider, IDisposable
{
    private const int LoggedHashPrefixLength = 12;

    private static readonly ILogger Logger = Log.ForContext<YouTubeClientProvider>();
    private readonly string _bootstrapCacheFilePath;
    private readonly Lock _gate = new();
    private readonly IPreferencesService? _preferencesService;
    private readonly ISessionService _sessionService;
    private CachedClient? _cached;
    private bool _disposed;

    public YouTubeClientProvider(ISessionService sessionService, IPreferencesService? preferencesService = null)
        : this(sessionService, null, preferencesService)
    {
    }

    internal YouTubeClientProvider(
        ISessionService sessionService,
        string? bootstrapCacheFilePath,
        IPreferencesService? preferencesService = null)
    {
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _preferencesService = preferencesService;
        _bootstrapCacheFilePath = string.IsNullOrWhiteSpace(bootstrapCacheFilePath)
            ? AtomicJsonFile.GetCacheFilePath("innertube-bootstrap.json")
            : bootstrapCacheFilePath;
    }

    public void Dispose()
    {
        YouTubeClient? evicted;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            evicted = _cached?.Client;
            _cached = null;
        }

        evicted?.Dispose();
    }

    public YouTubeClient GetClient()
    {
        return GetClient(false);
    }

    public YouTubeClient GetAuthenticatedClient()
    {
        return GetClient(true);
    }

    /// <summary>Pre-warms the current session's YoutubeAPI client in the background.</summary>
    public Task WarmupAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return Task.CompletedTask;

        try
        {
            return GetClient().WarmupAsync(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Debug(ex, "YoutubeAPI warmup skipped");
            return Task.CompletedTask;
        }
    }

    private YouTubeClient GetClient(bool requireAuthentication)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var cookies = _sessionService.GetManualSessionCookies();
        var cookieContent = cookies?.Format == SessionCookieFormat.NetscapeCookiesText
            ? cookies.Content
            : string.Empty;
        var hasCookieText = !string.IsNullOrWhiteSpace(cookieContent);
        if (requireAuthentication && !hasCookieText)
            throw new AuthenticationRequiredException(
                "This operation requires a valid authenticated YouTube session.");

        var language = _preferencesService?.GetPreferences().GetEffectiveYouTubeLanguage()
                       ?? AppPreferences.DefaultYouTubeLanguage;
        var sessionKey = $"{language}|{AtomicJsonFile.ComputeSha256Hex(cookieContent, zeroBuffer: true)}";

        // Fast path: check cached client by cookie hash before parsing Netscape cookies.
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cached is { } hit && string.Equals(hit.SessionKey, sessionKey, StringComparison.Ordinal))
            {
                if (requireAuthentication && !hit.IsAuthenticated)
                    throw new AuthenticationRequiredException(
                        "Stored YouTube session does not contain authentication cookies.");

                return hit.Client;
            }
        }

        YouTubeCookieAuthentication? authentication = null;
        if (hasCookieText)
            try
            {
                authentication = YouTubeCookieAuthentication.FromNetscape(cookieContent);
                if (!authentication.HasAuthenticationCookies)
                {
                    if (requireAuthentication)
                        throw new AuthenticationRequiredException(
                            "Stored YouTube session does not contain authentication cookies.");

                    authentication = null;
                }
            }
            catch (AuthenticationRequiredException)
            {
                throw;
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException)
            {
                if (requireAuthentication)
                    throw new AuthenticationRequiredException(
                        "Stored YouTube session cookies are invalid or corrupted.", exception);

                Logger.Warning(exception,
                    "Stored session cookies are invalid or corrupted; falling back to unauthenticated client");
                authentication = null;
            }

        YouTubeClient? evicted = null;
        YouTubeClient client;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cached is { } hit && string.Equals(hit.SessionKey, sessionKey, StringComparison.Ordinal))
            {
                if (requireAuthentication && !hit.IsAuthenticated)
                    throw new AuthenticationRequiredException(
                        "Stored YouTube session does not contain authentication cookies.");

                return hit.Client;
            }

            client = new YouTubeClient(new YouTubeClientOptions
            {
                Language = language,
                Authentication = authentication,
                BootstrapCacheFilePath = _bootstrapCacheFilePath
            });
            evicted = _cached?.Client;
            var previousKey = _cached?.SessionKey;
            _cached = new CachedClient(sessionKey, client, authentication is not null);

            Logger.Debug(
                "Created YoutubeAPI client for {AuthenticationState} session ({SessionHash}, {CookieCount} cookies)",
                authentication is null ? "anonymous" : "authenticated",
                TruncateHash(sessionKey),
                authentication?.Cookies.Count ?? 0);

            if (previousKey is not null)
                Logger.Debug("Evicted YoutubeAPI client ({SessionHash})", TruncateHash(previousKey));
        }

        evicted?.Dispose();
        return client;
    }

    private static string TruncateHash(string sessionKey)
    {
        return sessionKey.Length > LoggedHashPrefixLength ? sessionKey[..LoggedHashPrefixLength] : sessionKey;
    }

    private sealed record CachedClient(string SessionKey, YouTubeClient Client, bool IsAuthenticated);
}