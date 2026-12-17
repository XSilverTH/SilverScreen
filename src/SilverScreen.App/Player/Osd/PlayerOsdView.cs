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
    private ScopedDelay? _hideDelay;

    protected override void OnInitialized()
    {
        _enabled = preferences.GetPreferences().ShortcutOsdEnabled;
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

        PlayerOsdIcon.SetFromIconName(model.IconName);
        PlayerOsdLabel.SetText(model.Text);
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
        if (visible)
            Root.RemoveCssClass("player-osd-chrome-hidden");
        else
            Root.AddCssClass("player-osd-chrome-hidden");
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
