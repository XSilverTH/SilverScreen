using Adw;
using Giral;
using Giral.Adwaita;
using Serilog;
using SilverScreen.Core.Common;

namespace SilverScreen.Shell.Notifications;

/// <summary>
///     Thread-safe presentation notification service delegating to Giral's <see cref="Toasts" />
///     and <see cref="IUiDispatcher" />, while applying <see cref="DiagnosticSanitizer" /> to text messages.
/// </summary>
public sealed class NotificationService : INotificationService
{
    private static readonly ILogger Logger = Log.ForContext<NotificationService>();
    private IUiDispatcher? _dispatcher;
    private ToastOverlay? _overlay;
    private Toasts? _toasts;

    /// <summary>Gets a value indicating whether a ToastOverlay / Giral Toasts host is currently attached.</summary>
    public bool IsOverlayAttached => _toasts is not null || _overlay is not null;

    /// <inheritdoc />
    public void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        var toasts = _toasts;
        var dispatcher = _dispatcher;
        if (toasts is null || dispatcher is null)
        {
            Logger.Debug("Toast dropped (no overlay attached): {Message}", message);
            return;
        }

        var text = DiagnosticSanitizer.Sanitize(message.Trim());
        Logger.Debug("Enqueuing toast notification: {Message}", text);
        PostOnUiThread(dispatcher, () =>
        {
            if (ReferenceEquals(_toasts, toasts))
                toasts.Show(text);
        });
    }

    /// <inheritdoc />
    public void ShowToast(Toast toast)
    {
        ArgumentNullException.ThrowIfNull(toast);

        var overlay = _overlay;
        var dispatcher = _dispatcher;
        if (overlay is null || dispatcher is null)
        {
            Logger.Debug("Toast dropped (no overlay attached)");
            return;
        }

        Logger.Debug("Enqueuing toast instance");
        PostOnUiThread(dispatcher, () =>
        {
            if (ReferenceEquals(_overlay, overlay))
                overlay.AddToast(toast);
        });
    }

    /// <summary>
    ///     Shows a toast with a scoped action button using Giral's
    ///     <see cref="Toasts.ShowAction(string, string, Action, uint, ToastPriority)" />.
    /// </summary>
    public void ShowActionToast(string message, string buttonLabel, Action onClicked,
        uint timeout = 5, ToastPriority priority = ToastPriority.Normal)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        var toasts = _toasts;
        var dispatcher = _dispatcher;
        if (toasts is null || dispatcher is null)
        {
            Logger.Debug("Action toast dropped (no overlay attached): {Message}", message);
            return;
        }

        var text = DiagnosticSanitizer.Sanitize(message.Trim());
        PostOnUiThread(dispatcher, () =>
        {
            if (ReferenceEquals(_toasts, toasts))
                toasts.ShowAction(text, buttonLabel, onClicked, timeout, priority);
        });
    }

    /// <summary>
    ///     Attaches a Giral <see cref="Toasts" /> host and its backing <see cref="ToastOverlay" />.
    /// </summary>
    public void Attach(ToastOverlay overlay, Toasts toasts, IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(toasts);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _overlay = overlay;
        _toasts = toasts;
        _dispatcher = dispatcher;
        Logger.Debug("Attached Giral Toasts to NotificationService");
    }

    /// <summary>
    ///     Detaches the current toast host, preventing further notifications on retired views.
    /// </summary>
    public void Detach(Toasts? toasts = null)
    {
        if (toasts is not null && !ReferenceEquals(_toasts, toasts))
            return;
        _toasts = null;
        _overlay = null;
        _dispatcher = null;
        Logger.Debug("Detached Giral Toasts from NotificationService");
    }

    private static void PostOnUiThread(IUiDispatcher dispatcher, Action action)
    {
        try
        {
            if (dispatcher.CheckAccess())
                action();
            else
                dispatcher.Post(action);
        }
        catch (InvalidOperationException)
        {
            // Dispatcher sealed or view lifetime already retired during shutdown; drop late toast cleanly.
        }
    }
}