using System.Security;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Preferences;
using Object = GObject.Object;

namespace SilverScreen.Player.Osd;

/// <summary>
///     On-screen display (OSD) notification pill reactively displaying transient messages from
///     <see cref="PlayerViewModel" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerOsdView(
    PlayerViewModel viewModel,
    IPreferencesService preferences)
    : View<Revealer>
{
    private static readonly TimeSpan HoldDuration =
        TimeSpan.FromMilliseconds(PlayerOsdState.DefaultHoldDurationMilliseconds);

    private bool _enabled;
    private bool _isChromeVisible;
    private bool _nudgeParity;
    private ScopedDelay? _hideDelay;

    protected override void OnInitialized()
    {
        _enabled = preferences.GetPreferences().ShortcutOsdEnabled;
        _isChromeVisible = viewModel.IsChromeVisible;
        Root.SetVisible(false);
        Root.RevealChild = false;

        SignalHandler<Object, Object.NotifySignalArgs> onNotify = OnRevealerNotify;
        Object.NotifySignal.Connect(Root, onNotify, detail: "child-revealed");

        viewModel.OsdRequested += OnOsdRequested;
        preferences.PreferencesChanged += OnPreferencesChanged;

        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.IsChromeVisible, ApplyChromeVisible);
        bindings.Observe(static vm => vm.CurrentVideo, video =>
        {
            if (video is null) HideImmediate();
        });

        Lifetime.OnRetire(() =>
        {
            Object.NotifySignal.Disconnect(Root, onNotify);
            viewModel.OsdRequested -= OnOsdRequested;
            preferences.PreferencesChanged -= OnPreferencesChanged;
            HideImmediate();
        });
    }

    public void HideImmediate()
    {
        _hideDelay?.Cancel();
        _hideDelay = null;
        Root.RevealChild = false;
        Root.SetVisible(false);
    }

    private void OnOsdRequested(OsdDisplayModel model)
    {
        if (!_enabled || IsRetired) return;
        if (model.SuppressWhenChromeVisible && _isChromeVisible) return;

        var isIconOnly = model.IsIconOnly;
        var hasLevel = model.LevelFraction is not null;
        var hasSecondary = !string.IsNullOrEmpty(model.SecondaryText);
        var hasText = !string.IsNullOrEmpty(model.Text);

        PlayerOsdBadge.Spacing = hasLevel ? 14 : 10;
        SetCssClass(PlayerOsdBadge, "player-osd-icon-only", isIconOnly);
        SetCssClass(PlayerOsdBadge, "player-osd-with-level", hasLevel);
        SetCssClass(PlayerOsdBadge, "player-osd-dimmed", model.IsDimmed);
        ApplyNudge(model.Nudge);

        PlayerOsdIcon.Hexpand = isIconOnly;
        PlayerOsdIcon.Vexpand = isIconOnly;
        PlayerOsdIcon.SetFromIconName(model.IconName);

        if (model.LevelFraction is { } fraction)
        {
            PlayerOsdLevel.Fraction = Math.Clamp(fraction, 0.0, 1.0);
            PlayerOsdLevel.SetVisible(true);
        }
        else
        {
            PlayerOsdLevel.SetVisible(false);
        }

        if (hasSecondary || hasText)
        {
            if (hasSecondary && hasText)
            {
                var secondary = SecurityElement.Escape(model.SecondaryText!);
                var primary = SecurityElement.Escape(model.Text!);
                PlayerOsdLabel.SetMarkup($"<span alpha=\"65%\" weight=\"normal\">{secondary}</span> {primary}");
            }
            else
            {
                PlayerOsdLabel.SetText(hasText ? model.Text! : model.SecondaryText!);
            }

            PlayerOsdLabel.Xalign = hasLevel ? 1f : 0.5f;
            SetCssClass(PlayerOsdLabel, "player-osd-value-readout", hasLevel);
            PlayerOsdLabel.SetVisible(true);
        }
        else
        {
            PlayerOsdLabel.SetVisible(false);
        }

        Root.SetVisible(true);
        Root.RevealChild = true;

        _hideDelay?.Cancel();
        _hideDelay = ViewAsync.Delay(HoldDuration, () =>
        {
            _hideDelay = null;
            if (!IsRetired)
                Root.RevealChild = false;
        });
    }

    private void ApplyChromeVisible(bool visible)
    {
        if (IsRetired) return;
        _isChromeVisible = visible;
        SetCssClass(Root, "player-osd-chrome-hidden", !visible);
    }

    private void ApplyNudge(OsdNudgeDirection nudge)
    {
        PlayerOsdBadge.RemoveCssClass("player-osd-nudge-left-a");
        PlayerOsdBadge.RemoveCssClass("player-osd-nudge-left-b");
        PlayerOsdBadge.RemoveCssClass("player-osd-nudge-right-a");
        PlayerOsdBadge.RemoveCssClass("player-osd-nudge-right-b");

        if (nudge == OsdNudgeDirection.None) return;

        _nudgeParity = !_nudgeParity;
        var suffix = _nudgeParity ? "a" : "b";
        var dir = nudge == OsdNudgeDirection.Right ? "right" : "left";
        PlayerOsdBadge.AddCssClass($"player-osd-nudge-{dir}-{suffix}");
    }

    private static void SetCssClass(Widget widget, string className, bool active)
    {
        if (active)
            widget.AddCssClass(className);
        else
            widget.RemoveCssClass(className);
    }

    private void OnRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (Root is { ChildRevealed: false, RevealChild: false })
            Root.SetVisible(false);
    }

    private void OnPreferencesChanged(object? sender, AppPreferences prefs)
    {
        ViewAsync.Post(() =>
        {
            _enabled = prefs.ShortcutOsdEnabled;
            if (!_enabled)
                HideImmediate();
        });
    }
}
