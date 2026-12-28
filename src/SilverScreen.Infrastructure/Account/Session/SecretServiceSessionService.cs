using System.Security.Cryptography;
using System.Text;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Infrastructure.Common;
using YoutubeAPI;

namespace SilverScreen.Infrastructure.Account.Session;

/// <summary>
///     Persists the manual YouTube session in Secret Service. Construction starts restoration
///     asynchronously and never waits for the keyring; session state is published when the
///     operation completes. All later keyring access is asynchronous as well.
/// </summary>
public sealed class SecretServiceSessionService : ISessionService, ISecretServiceAvailability
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly ILogger Logger = Log.ForContext<SecretServiceSessionService>();
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _persistenceGate = new(1, 1);
    private readonly Task _restoreTask;
    private readonly string _signOutIntentPath;
    private readonly ICookieSecretStore _store;
    private readonly string? _tempRoot;
    private bool _isAvailable = true;
    private ManualSessionCookies? _manualCookies;

    public SecretServiceSessionService(string? tempRoot = null)
        : this(new DBusCookieSecretStore(), tempRoot)
    {
    }

    internal SecretServiceSessionService(ICookieSecretStore store, string? tempRoot = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _tempRoot = tempRoot;
        _signOutIntentPath = GetSignOutIntentPath(tempRoot);
        _restoreTask = Task.Run(RestoreStoredCookiesAsync);
    }

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return _isAvailable;
            }
        }
    }

    public event EventHandler? SessionChanged;

    public AccountSession GetCurrentSession()
    {
        lock (_gate)
        {
            return _manualCookies is null
                ? AccountSession.SignedOut
                : new AccountSession(
                    true,
                    "YouTube session",
                    HasManualSession: true,
                    CookieFormat: _manualCookies.Format);
        }
    }

    public ManualSessionCookies? GetManualSessionCookies()
    {
        lock (_gate)
        {
            return _manualCookies;
        }
    }

    public CookieFileLease? AcquireCookieFileLease()
    {
        lock (_gate)
        {
            if (_manualCookies is null || _manualCookies.Format != SessionCookieFormat.NetscapeCookiesText ||
                string.IsNullOrWhiteSpace(_manualCookies.Content))
                return null;

            return TemporaryCookieFile.CreateLease(_manualCookies.Content, _tempRoot);
        }
    }

    public CookieFileLease? CreateCookieFile()
    {
        return AcquireCookieFileLease();
    }

    public void SetManualSession(string cookieContent, SessionCookieFormat format)
    {
        SetManualSessionAsync(cookieContent, format).GetAwaiter().GetResult();
    }

    public async Task SetManualSessionAsync(string cookieContent, SessionCookieFormat format)
    {
        if (string.IsNullOrWhiteSpace(cookieContent))
            throw new ArgumentException("Manual session cookie content cannot be empty.", nameof(cookieContent));

        await _restoreTask.ConfigureAwait(false);
        await _persistenceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var encodedCookies = Encode(cookieContent);
            try
            {
                await _store.SaveAsync(encodedCookies).ConfigureAwait(false);
                ClearSignOutIntent();
                lock (_gate)
                {
                    _isAvailable = true;
                    _manualCookies = new ManualSessionCookies(format, cookieContent);
                }

                Logger.Information("Successfully persisted YouTube session to Secret Service (Format: {Format})",
                    format);
                SessionChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (SessionPersistenceException ex)
            {
                Logger.Error(ex, "Failed to persist YouTube session to Secret Service");
                lock (_gate)
                {
                    _isAvailable = false;
                }

                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encodedCookies);
            }
        }
        finally
        {
            _persistenceGate.Release();
        }
    }

    public void ClearSession()
    {
        ClearSessionAsync().GetAwaiter().GetResult();
    }

    public async Task ClearSessionAsync()
    {
        await _restoreTask.ConfigureAwait(false);
        await _persistenceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool changed;
            PersistSignOutIntent();
            try
            {
                await _store.DeleteAsync().ConfigureAwait(false);
                ClearSignOutIntent();
                lock (_gate)
                {
                    _isAvailable = true;
                    changed = _manualCookies is not null;
                    _manualCookies = null;
                }

                Logger.Information("Cleared YouTube session and secret store");
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _isAvailable = false;
                    changed = _manualCookies is not null;
                    _manualCookies = null;
                }

                Logger.Warning(ex,
                    "Failed to clear YouTube session in Secret Service; recovering local sign-out state and retaining sign-out intent for retry");
            }

            if (changed) SessionChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _persistenceGate.Release();
        }
    }

    internal Task WaitForRestoreAsync()
    {
        return _restoreTask;
    }

    private async Task RestoreStoredCookiesAsync()
    {
        try
        {
            if (File.Exists(_signOutIntentPath))
            {
                lock (_gate)
                {
                    _manualCookies = null;
                    _isAvailable = true;
                }

                Logger.Debug("Skipping YouTube session restoration because a pending sign-out intent exists");
                SessionChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            var restoredCookies = await LoadStoredCookiesAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _manualCookies = restoredCookies;
                _isAvailable = true;
            }

            Logger.Information("YouTube session {SessionState}",
                restoredCookies is not null ? "Restored" : "Not found");
        }
        catch (Exception exception)
        {
            Logger.Warning("Secret Service was unavailable while restoring the YouTube session: {Message}",
                DiagnosticSanitizer.Sanitize(exception.InnerException?.Message ?? exception.Message));
            Logger.Debug("Secret Service startup restoration error details: {Details}",
                DiagnosticSanitizer.Sanitize(exception.ToString()));
            lock (_gate)
            {
                _isAvailable = false;
                _manualCookies = null;
            }
        }

        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<ManualSessionCookies?> LoadStoredCookiesAsync()
    {
        byte[]? encodedCookies = null;
        try
        {
            encodedCookies = await _store.LoadAsync().ConfigureAwait(false);
            if (encodedCookies is null) return null;

            string content;
            try
            {
                content = StrictUtf8.GetString(encodedCookies);
            }
            catch (DecoderFallbackException)
            {
                throw new SessionPersistenceException();
            }

            if (string.IsNullOrWhiteSpace(content))
                return null;

            try
            {
                if (!YouTubeCookieAuthentication.FromNetscape(content).HasAuthenticationCookies)
                {
                    Logger.Warning("Stored YouTube session contains no authentication cookies; ignoring it");
                    return null;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException)
            {
                Logger.Warning(exception, "Stored YouTube session cookies are invalid; ignoring them");
                return null;
            }

            return new ManualSessionCookies(SessionCookieFormat.NetscapeCookiesText, content);
        }
        finally
        {
            if (encodedCookies is not null) CryptographicOperations.ZeroMemory(encodedCookies);
        }
    }

    private void PersistSignOutIntent()
    {
        try
        {
            AtomicJsonFile.WriteRaw(_signOutIntentPath, static stream => stream.WriteByte((byte)'1'), 64);
        }
        catch (Exception exception)
        {
            Logger.Warning(exception,
                "Could not persist the pending sign-out intent; keyring deletion will still be attempted");
        }
    }

    private void ClearSignOutIntent()
    {
        try
        {
            File.Delete(_signOutIntentPath);
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Could not clear the persisted sign-out intent");
        }
    }

    private static string GetSignOutIntentPath(string? tempRoot)
    {
        return !string.IsNullOrWhiteSpace(tempRoot)
            ? Path.Combine(tempRoot, $".{ApplicationPaths.Slug}-signed-out")
            : Path.Combine(ApplicationPaths.ConfigAppDirectory, "sign-out-intent");
    }

    private static byte[] Encode(string cookieContent)
    {
        try
        {
            return StrictUtf8.GetBytes(cookieContent);
        }
        catch (EncoderFallbackException)
        {
            throw new SessionPersistenceException();
        }
    }
}