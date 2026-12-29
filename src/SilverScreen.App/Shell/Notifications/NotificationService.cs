using Adw;
using Giral;
using Giral.Adwaita;
using Serilog;
using SilverScreen.Common;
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

    public bool IsOverlayAttached => _toasts is not null;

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
        dispatcher.TryDispatch(() =>
        {
            if (ReferenceEquals(_toasts, toasts))
                toasts.Show(text);
        });
    }

    public void ShowActionToast(string message, string actionLabel, Action onAction)
    {
        ArgumentNullException.ThrowIfNull(onAction);
        if (string.IsNullOrWhiteSpace(message) || string.IsNullOrWhiteSpace(actionLabel))
            return;

        var overlay = _overlay;
        var dispatcher = _dispatcher;
        if (overlay is null || dispatcher is null)
            return;

        var text = DiagnosticSanitizer.Sanitize(message.Trim());
        var label = actionLabel.Trim();
        dispatcher.TryDispatch(() =>
        {
            if (!ReferenceEquals(_overlay, overlay))
                return;

            var toast = Toast.New(text);
            toast.SetButtonLabel(label);
            toast.OnButtonClicked += (_, _) => onAction();
            overlay.AddToast(toast);
        });
    }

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

    public void Detach(Toasts? toasts = null)
    {
        if (toasts is not null && !ReferenceEquals(_toasts, toasts))
            return;
        _overlay = null;
        _toasts = null;
        _dispatcher = null;
        Logger.Debug("Detached Giral Toasts from NotificationService");
    }
}