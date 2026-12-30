using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using SilverScreen.Core.Account.Profile;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using YoutubeAPI;

namespace SilverScreen.Account.Profile;

public enum AccountProfilePresentationStatus
{
    SignedOut,
    Checking,
    Ready,
    Rejected,
    Unavailable
}

public sealed class AccountViewModel : ObservableObject, IDisposable
{
    private const string InvalidCookiesErrorMessage =
        "That doesn't look like a cookies.txt file with valid YouTube login credentials — export Netscape-format cookies while logged into YouTube and paste the whole file contents.";

    private static readonly ILogger Logger = Log.ForContext<AccountViewModel>();
    private readonly IAccountProfileService _accountProfileService;
    private readonly Action<Action>? _mainThreadDispatch;
    private readonly IOfflineModeService? _offlineMode;
    private readonly IPreferencesService? _preferencesService;
    private readonly ISessionService _sessionService;
    private readonly IWatchHistoryPauseState? _watchHistoryPause;
    private bool _disposed;
    private AccountProfile? _profile;
    private CancellationTokenSource? _profileCancellation;
    private AccountSession _session;

    public AccountViewModel(
        IAccountProfileService accountProfileService,
        ISessionService sessionService,
        Action<Action>? mainThreadDispatch = null,
        IPreferencesService? preferencesService = null,
        IWatchHistoryPauseState? watchHistoryPause = null,
        IOfflineModeService? offlineMode = null)
    {
        _accountProfileService = accountProfileService;
        _sessionService = sessionService;
        _mainThreadDispatch = mainThreadDispatch;
        _preferencesService = preferencesService;
        _watchHistoryPause = watchHistoryPause;
        _offlineMode = offlineMode;
        _session = _sessionService.GetCurrentSession();
        _sessionService.SessionChanged += OnSessionChanged;
        if (_preferencesService is not null)
            _preferencesService.PreferencesChanged += OnPreferencesChanged;
        if (_watchHistoryPause is not null)
            _watchHistoryPause.Changed += OnWatchHistoryPauseChanged;
        if (_offlineMode is not null)
            _offlineMode.OfflineModeChanged += OnOfflineModeChanged;
        RefreshProfile();
    }

    private AccountSession Session
    {
        get => _session;
        set
        {
            _session = value;
            _profile = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasManualSession));
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(AvatarUrl));
            OnPropertyChanged(nameof(PresentationStatus));
            OnPropertyChanged(nameof(IsWatchHistoryPauseIndicatorVisible));
            OnPropertyChanged(nameof(HeaderTooltipText));
            StateChanged?.Invoke(this, EventArgs.Empty);
            RefreshProfile();
        }
    }

    public AccountProfilePresentationStatus ProfileStatus { get; private set; } =
        AccountProfilePresentationStatus.SignedOut;

    public AccountProfilePresentationStatus PresentationStatus =>
        !HasManualSession ? AccountProfilePresentationStatus.SignedOut : ProfileStatus;

    public bool HasManualSession => SessionGate.RequireSignedIn(_sessionService);

    public string? ManualSessionError
    {
        get;
        private set => SetProperty(ref field, value, StringComparer.Ordinal);
    }

    public string DisplayName => _profile?.DisplayName ?? (string.IsNullOrWhiteSpace(Session.DisplayName)
        ? "YouTube session"
        : Session.DisplayName);

    public string? AvatarUrl => _profile?.AvatarUrl ?? Session.AvatarUrl;

    public bool IsWatchHistoryTrackingEnabled =>
        _preferencesService?.GetPreferences().YouTubePlaybackTelemetryEnabled ?? false;

    public bool IsWatchHistoryPaused
    {
        get => _watchHistoryPause?.IsPaused ?? false;
        set
        {
            if (_watchHistoryPause is null || (value && !IsWatchHistoryTrackingEnabled))
                return;
            _watchHistoryPause.SetPaused(value);
        }
    }

    public bool IsWatchHistoryPauseIndicatorVisible =>
        !IsOfflineMode
        && HasManualSession
        && ProfileStatus == AccountProfilePresentationStatus.Ready
        && IsWatchHistoryTrackingEnabled
        && IsWatchHistoryPaused;

    public bool IsOfflineMode => _offlineMode?.IsOfflineMode ?? false;

    public OfflineModeReason OfflineReason => _offlineMode?.Reason ?? OfflineModeReason.None;

    public string HeaderTooltipText
    {
        get
        {
            if (IsOfflineMode)
                return "Offline mode";

            return PresentationStatus switch
            {
                AccountProfilePresentationStatus.Ready => IsWatchHistoryPauseIndicatorVisible
                    ? $"YouTube account: {DisplayName} — Watch history paused"
                    : $"YouTube account: {DisplayName}",
                AccountProfilePresentationStatus.Checking => "Checking YouTube account",
                AccountProfilePresentationStatus.Rejected => "YouTube session expired — sign in again",
                AccountProfilePresentationStatus.Unavailable => "Couldn’t verify YouTube account — retry",
                _ => "Sign in to YouTube"
            };
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _profileCancellation?.Cancel();
        _profileCancellation?.Dispose();
        _sessionService.SessionChanged -= OnSessionChanged;
        if (_preferencesService is not null)
            _preferencesService.PreferencesChanged -= OnPreferencesChanged;
        if (_watchHistoryPause is not null)
            _watchHistoryPause.Changed -= OnWatchHistoryPauseChanged;
        if (_offlineMode is not null)
            _offlineMode.OfflineModeChanged -= OnOfflineModeChanged;
    }

    public void SetOfflineMode(bool offline)
    {
        _offlineMode?.SetOfflineMode(offline, offline ? OfflineModeReason.Manual : OfflineModeReason.None);
    }

    public event EventHandler? StateChanged;

    public async Task<bool> SaveManualSessionAsync(string cookieContent)
    {
        Logger.Debug("SaveManualSessionAsync called");
        if (string.IsNullOrWhiteSpace(cookieContent))
        {
            SetManualSessionError("Nothing to save — paste the contents of your cookies.txt file first.");
            return false;
        }

        var trimmed = cookieContent.Trim();
        try
        {
            if (!YouTubeCookieAuthentication.FromNetscape(trimmed).HasAuthenticationCookies)
            {
                SetManualSessionError(InvalidCookiesErrorMessage);
                return false;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Logger.Warning(exception, "Manual session content was rejected");
            SetManualSessionError(InvalidCookiesErrorMessage);
            return false;
        }

        var (succeeded, error) = await PersistSessionAsync(trimmed);
        SetManualSessionError(error);
        return succeeded;
    }

    private async Task<(bool Succeeded, string? Error)> PersistSessionAsync(string cookieContent)
    {
        try
        {
            await _sessionService.SetManualSessionAsync(cookieContent, SessionCookieFormat.NetscapeCookiesText)
                .ConfigureAwait(false);
            return (true, null);
        }
        catch (SessionPersistenceException exception)
        {
            Logger.Warning(exception, "Failed to persist YouTube session");
            return (false, "Could not save the session — the system keyring (Secret Service) is unavailable.");
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            Logger.Warning(exception, "Manual session content was rejected");
            return (false, InvalidCookiesErrorMessage);
        }
    }

    private void SetManualSessionError(string? error)
    {
        ManualSessionError = error;
    }

    public async Task ClearSessionAsync()
    {
        Logger.Debug("Clearing active YouTube session");
        try
        {
            await _sessionService.ClearSessionAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "Failed to clear YouTube session");
        }
    }

    private void OnSessionChanged(object? sender, EventArgs eventArgs)
    {
        if (_disposed) return;
        DispatchToMainThread(() =>
        {
            if (!_disposed)
                Session = _sessionService.GetCurrentSession();
        });
    }

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        if (_disposed) return;
        if (!preferences.YouTubePlaybackTelemetryEnabled)
            _watchHistoryPause?.SetPaused(false);

        DispatchToMainThread(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(IsWatchHistoryTrackingEnabled));
            OnPropertyChanged(nameof(IsWatchHistoryPaused));
            OnPropertyChanged(nameof(IsWatchHistoryPauseIndicatorVisible));
            OnPropertyChanged(nameof(HeaderTooltipText));
        });
    }

    private void OnWatchHistoryPauseChanged(object? sender, EventArgs eventArgs)
    {
        if (_disposed) return;
        DispatchToMainThread(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(IsWatchHistoryPaused));
            OnPropertyChanged(nameof(IsWatchHistoryPauseIndicatorVisible));
            OnPropertyChanged(nameof(HeaderTooltipText));
        });
    }

    private void OnOfflineModeChanged(object? sender, OfflineModeChangedEventArgs e)
    {
        if (_disposed) return;
        DispatchToMainThread(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(IsOfflineMode));
            OnPropertyChanged(nameof(OfflineReason));
            OnPropertyChanged(nameof(IsWatchHistoryPauseIndicatorVisible));
            OnPropertyChanged(nameof(HeaderTooltipText));
            StateChanged?.Invoke(this, EventArgs.Empty);

            if (e.IsOfflineMode)
            {
                _profileCancellation?.Cancel();
                _profileCancellation?.Dispose();
                _profileCancellation = null;
            }
            else
            {
                RefreshProfile();
            }
        });
    }

    public void RefreshProfile()
    {
        _profileCancellation?.Cancel();
        _profileCancellation?.Dispose();
        _profileCancellation = null;
        _profile = null;

        if (_disposed || IsOfflineMode)
            return;

        if (!SessionGate.RequireSignedIn(_sessionService))
        {
            SetProfileStatus(AccountProfilePresentationStatus.SignedOut);
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(AvatarUrl));
            return;
        }

        var cachedProfile = _accountProfileService.TryGetCachedProfile();
        if (cachedProfile is not null)
        {
            _profile = cachedProfile;
            SetProfileStatus(AccountProfilePresentationStatus.Ready);
        }
        else
        {
            SetProfileStatus(AccountProfilePresentationStatus.Checking);
        }

        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(AvatarUrl));
        var cancellation = new CancellationTokenSource();
        _profileCancellation = cancellation;
        LoadProfileAsync(cancellation, cancellation.Token).FireAndForget(Logger);
    }

    private async Task LoadProfileAsync(CancellationTokenSource request, CancellationToken cancellationToken)
    {
        AccountProfileResult result;
        try
        {
            result = await _accountProfileService.GetCurrentProfileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Logger.Warning("Failed to load current YouTube account profile. Failure details: {FailureDetails}",
                DiagnosticSanitizer.Sanitize(exception.ToString()));
            result = new AccountProfileResult.TemporaryFailure();
        }

        if (_disposed || request.IsCancellationRequested || !ReferenceEquals(_profileCancellation, request))
            return;

        DispatchToMainThread(() =>
        {
            if (_disposed || request.IsCancellationRequested || !ReferenceEquals(_profileCancellation, request))
                return;

            if (result is AccountProfileResult.TemporaryFailure &&
                _profile is not null &&
                ProfileStatus == AccountProfilePresentationStatus.Ready)
                return;

            _profile = result is AccountProfileResult.Success(var profile) ? profile : null;
            var status = result switch
            {
                AccountProfileResult.Success => AccountProfilePresentationStatus.Ready,
                AccountProfileResult.AuthenticationRequired or AccountProfileResult.AuthenticationRejected =>
                    AccountProfilePresentationStatus.Rejected,
                AccountProfileResult.TemporaryFailure => AccountProfilePresentationStatus.Unavailable,
                _ => throw new UnreachableException()
            };
            SetProfileStatus(status);
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(AvatarUrl));
        });
    }

    private void DispatchToMainThread(Action action)
    {
        if (_mainThreadDispatch is not null)
            _mainThreadDispatch(action);
        else
            action();
    }

    private void SetProfileStatus(AccountProfilePresentationStatus status)
    {
        if (ProfileStatus == status)
            return;
        ProfileStatus = status;
        OnPropertyChanged(nameof(ProfileStatus));
        OnPropertyChanged(nameof(PresentationStatus));
        OnPropertyChanged(nameof(IsWatchHistoryPauseIndicatorVisible));
        OnPropertyChanged(nameof(HeaderTooltipText));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}