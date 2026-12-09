# SilverScreen → Giral Experimental Migration Report

This document summarizes the completed architectural migration of SilverScreen (`src/SilverScreen.App`) from `XSTH.Blueprint.Helpers` / manual Gir.Core plumbing to **Giral** on branch `experimental/giral`.

---

## 1. Evaluated Giral Provenance & Package Consumption

- **Branch:** `experimental/giral` (branched from `master` at `e603cd4`)
- **Final Giral Packages Consumed:** `Giral` `0.1.0-alpha.6` and `Giral.Adwaita` `0.1.0-alpha.6` via standard NuGet `<PackageReference>`s (`Directory.Packages.props` + `./artifacts/giral-feed` configured in `nuget.config`).
- **Giral Source Commit:** `745c52cc222fac01fc7f951b406c74973f395194` (`Bump preview package version to 0.1.0-alpha.6`, following `1a3e190` `Make View.ViewAsync/Async thread-safe after context attachment (GIRAL-014)`).
- **Iterative Progression:** Evaluated across six preview releases (`0.1.0-alpha.1` → `0.1.0-alpha.6`). All **14 framework issues** (`GIRAL-001` through `GIRAL-014`) discovered during this migration were logged in [GIRAL_FEEDBACK.md](GIRAL_FEEDBACK.md) and resolved in the framework packages rather than worked around inside SilverScreen.
- **Zero Packaging Shortcuts:** SilverScreen does not use `ProjectReference` to Giral, does not import Giral internal `.targets`, does not reference generator DLLs by path, and builds cleanly with no dependency on the `../Giral` source checkout.
- **Net Presentation Code Reduction:** Across the 7 migration commits in `src/SilverScreen.App`, presentation code shrank by **~2,122 net lines** (`+7,206 / -9,328`) while gaining a native `Adw.ShortcutsDialog`, unified `CommandRegistry` with live conflict detection, multi-window scope isolation, and declarative Blueprint composition.

---

## 2. Architectural Redesign Summary

### Application Hosting & Window-Scoped DI
- Replaced `Shell/App.cs`, `Shell/ApplicationLifetime.cs`, and manual `Adw.Application` wiring in `Program.cs` with `AdwaitaApplication.CreateBuilder`:
  - `UseMetadata`, `UseCss("Styles/main.css")`, `UseCss("Styles/player.css")`, `UseIconPath("Assets")`, `UseShortcutOverrides(shortcutStore)`, `UseErrorHandling`, `ConfigureActions` (`app.quit`), `UseStartup`, `UseCommandLine` (supporting `--smoke` and secondary-instance search query forwarding), and `UseMainWindow<MainWindow>()`.
- Separated application-wide domain singletons from **window-scoped** presentation services (`ShellNavigator`, `NotificationService`, `ShellRefreshCoordinator`, `WindowEmbeddedPlayerPresenter`, `PlayerDependencies`, `AccountViewModel`, `QueueViewModel`, `SearchViewModel`, `VideoCardServices`), enabling clean multi-window isolation verified at runtime.

### Unified Command, Action, Menu & Keyboard Shortcut Redesign
- Eliminated the entire legacy keyboard-only shortcut architecture (`PlayerShortcutController`, `PlayerShortcutWiring`, `SimpleActionFactory`, and the 20 hardcoded shortcut rows in `PreferencesDialog`).
- Declared all **29 commands** (`app.quit`, 7 `win.*` commands, 20 `player.*` commands, plus the non-overview shell `Escape` shortcut) from a single source of truth via Giral `[Action]` / `ActionScope` + `CommandMetadata` grouped into:
  - **General**, **Navigation**, **Playback**, **Seeking**, **Volume**, **Player appearance**, and **Queue and playlists**.
- Unified UI controls directly onto those actions via Blueprint `action-name: "view.*"` / `"win.*"` (player header fullscreen, center seek/play-pause, controls bar prev/next/subtitle, header queue toggle, primary menu).
- Added the native Libadwaita **`Adw.ShortcutsDialog`** (`win.shortcuts`, `<Control>question`) generated directly from `CommandRegistry` via `Root.PresentShortcutsDialog(Context, ...)`.
- Redesigned `PreferencesDialog`'s **Keybinds** page to build `Adw.PreferencesGroup`s dynamically from `CommandRegistry.Commands` using native `Adw.ShortcutLabel` keycaps, live conflict detection with inline `Adw.Toast`, Clear, Reset, Reset All, and a button to launch the native shortcuts overview.
- Preserved existing user customizations through `PreferencesShortcutOverrideStore : IShortcutOverrideStore`, which migrates legacy `AppPreferences.Shortcuts` entries and synchronizes overrides with both `shortcuts.json` (NativeAOT-safe) and `preferences.json`.
- Scoped player bare-key shortcuts (`space|k`, `j`, `l`, `m`, `f`, `Escape`, etc.) with `ActiveOnly = true, AllowBareKeys = true, ContextGroup = "player"`, ensuring they activate only while `EmbeddedPlayerView` is active, never fire while typing in `Gtk.Editable`/`Gtk.TextView`, and have **0 conflicts** in both Shell and Player states.

### Navigation & Declarative View Composition
- Replaced `NavigationService` and `ShellNavigationHostView` with Giral's native **`DestinationSelector`** (over `Adw.ViewStack` with `NavigationDestinationOptions { IconName = ... }` inside `ShellPrimaryView`) combined with **`NavigationController`** (over `Adw.NavigationView` in `MainWindow` for typed `SearchResultsView` and `ChannelView` push/pop routes) coordinated by `ShellNavigator`.
- Adopted declarative `[View(Composable = true)]` Blueprint composition (`using SilverScreen 1.0;`) and `IFeatureScope` across:
  - `EmbeddedPlayerView` (`Lazy = true` + `IFeatureScope` sharing `LibMpvPlayer`, `PlaybackSession`, `DesktopMediaIntegration`, `PlayerFeatureBridge`, `PlayerLinkRouter`, `CommentsViewModel`, and `QueueViewModel` across all 13 declaratively mounted child overlay/sidebar views, deleting `PlayerOverlayComposer`).
  - `ChannelView` (`IFeatureScope` sharing `ChannelViewModel` across `ChannelHeaderView`, `ChannelProfileCardView`, `ChannelControlsBarView`, `ChannelAboutPopoverView`, and `VideoListView`).
  - `SubscriptionsView` (`IFeatureScope` sharing `SubscriptionsViewModel` and `SubscriptionsBarActions` across `SubscriptionsChannelBarView`, `SubscriptionsChannelPillView`, and `VideoListView`).
  - `QueueView` (`IFeatureScope` sharing `QueueRowCoordinator`) and `CommentsView` (`IFeatureScope` sharing `CommentsRowContext`).

### Collections, Reactive Bindings & Async Presentation
- Replaced manual `Gtk.StringList` + `SignalListItemFactory` + `ConditionalWeakTable` + prefix/suffix diffing with Giral **`BindItems`** + `CollectionModel<T, TKey>` + `Template<TView>()` across:
  - `VideoListView` (`Gtk.GridView`), `SubscriptionsChannelBarView` (`Gtk.ListView`), `QueueView` (`Gtk.ListView` with `AllowReorder(ReorderOptions)` + `ItemContext.SetDragHandle(Grip)`), `LibraryView` (both `Gtk.Box` active downloads and `Gtk.GridView` offline library), `CommentsView` (`Gtk.ListView`), `SearchPopoverView` (`Gtk.ListBox`), and `PlayerInfoPanelView` (`Adw.WrapBox` inline `ItemTemplate<string, Button>`).
- Adopted compile-time intercepted `Bind(...)`, `Observe(...)` (`GIRAL-011`), multi-source `.From(...)` (`GIRAL-013`), and `.FromAsync(...).LatestWins().Owned()` for thumbnails and avatars (automatic cancellation, stale-result rejection, and `Gdk.Texture` ownership disposal).
- Replaced `DisposeScope`, `Lifetime.Timeout`, `GtkUiDispatch`, and ad-hoc CTS/generation counters across all player controllers with Giral `LifetimeScope` + `AsyncScope` (`Delay`, `Repeat`, `Post`, `LatestWins`, `Idle`).

### Managed Dialogs & Desktop Integration
- Replaced manual `Adw.Dialog` wiring and deprecated `Gtk.FileChooserNative` with Giral `PresentDialog<PreferencesDialog>`, `ShowDialogAsync<DownloadOptionsDialog, DownloadOptionsRequest, DownloadOptionsResult>` (`DialogTicket<T>`), `FilePicker` (`Files.OpenAsync` / `SelectFolderAsync`), `AdwaitaDialogs`, `Toasts`, `TextClipboard`, `UriLauncher`, `Appearance`, and `WindowStateTracking` (`PreferencesWindowStateStore` + `WindowStateOptions.WithoutFullscreen`).

---

## 3. Removed Obsolete Infrastructure vs. Retained App-Specific Infrastructure

### Removed Obsolete SilverScreen Infrastructure
| Removed File / System | Replaced By (Giral) |
|---|---|
| `Shell/App.cs` | `AdwaitaApplication.CreateBuilder` in `Program.cs` |
| `Shell/ApplicationLifetime.cs` + `ApplicationLifetimeTests.cs` | `RunningApplication` + `LifetimeScope` |
| `Player/GtkUiDispatch.cs` | `IUiDispatcher` + `AsyncScope` |
| `Common/SimpleActionFactory.cs` | `[Action]` + `ActionScope` + `NativeMenu` |
| `Player/PlayerOverlayComposer.cs` | Declarative `[View(Composable = true)]` Blueprint `ViewHost`s + `IFeatureScope` |
| `Player/Shortcuts/PlayerShortcutController.cs` | Giral `[Action]` + `CommandRegistry` + `Shortcuts` |
| `Player/Shortcuts/PlayerShortcutWiring.cs` | Declarative Blueprint `action-name` + `PreferencesShortcutOverrideStore` |
| `Shell/Navigation/NavigationService.cs` | `DestinationSelector` + `NavigationController` + slim `ShellNavigator` |
| `Shell/Navigation/ShellNavigationHostView.blp`/`.cs` | `MainWindow`'s `Adw.NavigationView` + `ShellPrimaryView`'s `Adw.ViewStack` |
| `Browsing/Subscriptions/SubscriptionsChannelContextMenu.cs` | `ItemActions("channel-item")` + `NativeMenu.Create(Commands)` |
| `QueueRowBinding` + `QueueItemRowViewTests.cs` | `BindItems.AllowReorder` + `ItemContext` (`Index`, `Count`, `SetDragHandle`) |
| `XSTH.Blueprint.Helpers` dependency (`ViewBase`, `WindowBase`, `DisposeScope`, `BindingScope`, `GResourceHelper`) | `Giral` + `Giral.Adwaita` packages |

### Remaining SilverScreen Infrastructure (and Why It Stays App-Specific)
- **`SilverScreen.Core` & `SilverScreen.Infrastructure`:** YouTube API client/resolvers, feeds, search/suggestions, channels, subscriptions, history, comments, SponsorBlock, ReturnYouTubeDislike, playback telemetry/progress, `yt-dlp` download coordinator & JSON local library, external `mpv` playback, Discord Rich Presence, Secret Service cookie store, thumbnail HTTP/disk cache, `FilePreferencesService`, `YouTubeRichText`, `DiagnosticSanitizer`.
- **Native `libmpv` & OpenGL rendering (`LibMpvNative`, `LibMpvPlayer`, `PlayerSurfaceView`):** `LC_NUMERIC` pinning, native render context callbacks, and `Gtk.GLArea` `MakeCurrent`/`Render`/`ShutdownRenderer` lifecycle.
- **Native WebKit auth helper (`Auth/auth.c`, `--auth` fast-path, `NativeAuthService`):** Process-isolated YouTube OAuth/cookie capture.
- **D-Bus MPRIS2 & idle inhibition (`Dbus/*.xml`, `DesktopMediaIntegration`):** Media-player-specific MPRIS2 protocol via `Tmds.DBus.Generator`.
- **Custom media drawing & rich text (`PlayerStreamDelayController`, `PlayerSponsorBlockController`, `CommentRowView` Cairo thread gutter, `RichTextViewController`, `PlayerChapterOverlay`, `ImagePixbufLoader`):** Domain-specific GTK/Cairo rendering and image scaling.
- **Thin domain adapters (`ShellNavigator`, `NotificationService`, `PreferencesShortcutOverrideStore`, `PreferencesWindowStateStore`):** Bridge SilverScreen's domain `INavigationService`, `INotificationService` (`DiagnosticSanitizer`), and `AppPreferences` persistence schema to Giral's framework primitives.

---

## 4. Before-and-After Consumer Code Examples

### A. Unified Playback Commands & Native Shortcuts Overview
**Before (`PlayerShortcutController.cs` + `PlayerShortcutWiring.cs` + 20 hardcoded rows in `PreferencesDialog.blp`):**
Separate manual `EventControllerKey` keyval matching, manual editable-widget focus checks, separate `SimpleActionFactory` button wiring, and 20 duplicated XML rows in `PreferencesDialog.blp` with no standard Libadwaita shortcuts dialog.

**After (`EmbeddedPlayerView.cs` + `MainWindow.cs`):**
```csharp
// EmbeddedPlayerView.cs — single source of truth for buttons, shortcuts, Keybinds editor & Adw.ShortcutsDialog
[Action("view.toggle-pause",
    ShortcutId = SilverScreenCommands.TogglePause,
    Title = "Play / Pause",
    Category = "Playback",
    CategoryOrder = 20,
    Order = 1,
    Shortcut = "space|k",
    ActiveOnly = true,
    AllowBareKeys = true,
    ContextGroup = "player")]
private void TogglePauseCommand() => TogglePlaybackWithOsd();

// PlayerCenterControlsView.blp — button invokes the exact same action
Gtk.Button center_play_button { action-name: "view.toggle-pause"; }

// MainWindow.cs — native Libadwaita Adw.ShortcutsDialog built automatically from CommandRegistry
[Action("win.shortcuts", ShortcutId = SilverScreenCommands.Shortcuts, Title = "Keyboard Shortcuts",
    Category = "General", CategoryOrder = 0, Order = 20, Shortcut = "<Control>question")]
private void OpenShortcutsDialog() =>
    Root.PresentShortcutsDialog(Context, new AdwaitaShortcutsOptions { IncludeUnassigned = false, OnlyActive = false });
```

### B. Virtualized Drag-Reorderable Queue (`QueueView` & `QueueItemRowView`)
**Before:** Manual `Gtk.StringList` + `NoSelection` + `SignalListItemFactory` + `ConditionalWeakTable<ListItem, QueueItemRowView>` + hand-written `QueueRowBinding` + manual `DragSource`/`DropTarget` midpoint calculation.

**After (`QueueView.cs` + `QueueItemRowView.cs`):**
```csharp
// QueueView.cs
ViewBindings.BindItems(QueueList)
    .ItemsSource(_queueModel)
    .Selection(ItemSelectionMode.None)
    .AllowReorder(new ReorderOptions { DraggingCssClass = "queue-dragging", DropBeforeCssClass = "queue-drop-before",
        DropAfterCssClass = "queue-drop-after", ShowDragPreview = true }, OnItemsReordered)
    .Template<QueueItemRowView>()
    .Connect();

// QueueItemRowView.cs
protected override void OnItemInitialized(ItemContext itemContext) => itemContext.SetDragHandle(Grip);

protected override void OnViewModelBound()
{
    Bindings.Observe(queueViewModel, static vm => vm.State, _ => UpdatePositionAndPlaybackState());
    Bind(ThumbnailPicture, p => p.Paintable)
        .FromAsync(ct => LoadThumbnailAsync(ViewModel.Video, ct))
        .LatestWins()
        .Owned()
        .PendingValue(null);
}
```

### C. Reactive ViewModel + Multi-Source Declarative Bindings (`AccountHeaderButtonView.cs`)
```csharp
[View(Composable = true)]
public sealed partial class AccountHeaderButtonView(AccountViewModel viewModel, IThumbnailService thumbnails)
    : View<MenuButton, AccountViewModel>(viewModel)
{
    protected override void OnViewModelBound()
    {
        Bind(AccountStatusStack, s => s.VisibleChildName)
            .From(vm => vm.HasManualSession, vm => vm.ProfileStatus, static (hasManual, status) =>
            {
                var effective = hasManual ? status : AccountProfilePresentationStatus.SignedOut;
                return effective switch
                {
                    AccountProfilePresentationStatus.Ready => "avatar",
                    AccountProfilePresentationStatus.Checking => "checking",
                    AccountProfilePresentationStatus.Rejected or AccountProfilePresentationStatus.Unavailable => "warning",
                    _ => "signed_out"
                };
            });

        Bind(AccountAvatar, a => a.CustomImage)
            .FromAsync(vm => vm.HasManualSession && vm.ProfileStatus == AccountProfilePresentationStatus.Ready
                ? vm.AvatarUrl : null, LoadAvatarAsync)
            .LatestWins()
            .Owned()
            .PendingValue(null);
    }
}
```

---

## 5. Verification Results

### Build, Unit Tests & NativeAOT

| Metric | Baseline (`master` @ `e603cd4`) | Migrated (`experimental/giral` @ `0.1.0-alpha.5`) |
|---|---|---|
| Solution Build (`SilverScreen.slnx`, `TreatWarningsAsErrors=true`) | 0 warnings, 0 errors | **0 warnings, 0 errors** (50 Blueprints + `Giral.Generator` + `Tmds.DBus.Generator`) |
| Clean Debug Build (`SilverScreen.App`) | `10.89 s` | **`9.70 s`** (`-10.9%` faster) |
| Incremental Debug Build (`SilverScreen.App`) | `1.08 s` | **`1.59 s`** (touching `MainWindow.cs`) |
| Unit Tests (`dotnet test SilverScreen.slnx`) | 792 passed, 0 failed (`545 ms`) | **790 passed, 0 failed, 0 skipped** (`586 ms`; removed 2 deleted-infra suites, added `PreferencesGiralStoresTests` & `RegisterActivePage` tests) |
| Linux x64 NativeAOT Publish (`-c Release -r linux-x64 -p:PublishAot=true`) | Supported | **PASS** — `25.3 s`, `20 MB` native binary, **0 trim/AOT warnings** |
| NativeAOT Runtime `--smoke` (`gtk4-broadwayd`, `G_DEBUG=fatal-criticals`) | — | **PASS** — `silverscreen: smoke ok`, `EXIT_CODE=0`, **`642 ms` total** (includes `350 ms` smoke delay → **~292 ms** cold startup + window init + teardown), 0 errors, 0 GTK criticals |

### Steady-State Memory & Binary Size Comparison (`master` vs. `experimental/giral`)

Measured identically across **3 cold runs each** under isolated `XDG_*` directories + `gtk4-broadwayd` + `dbus-run-session` after `2.5 s` steady-state startup (median of 3 trials):

| Metric | `master` (`XSTH.Blueprint.Helpers`) | `experimental/giral` (`Giral 0.1.0-alpha.6`) | Delta |
|---|---|---|---|
| **Debug JIT — `VmRSS`** | `144.3 MiB` (`147,800 KiB`) | `149.1 MiB` (`152,704 KiB`) | `+4.8 MiB` (`+3.3%`) |
| **Debug JIT — `VmHWM` (Peak RSS)** | `171.0 MiB` (`175,108 KiB`) | `176.6 MiB` (`180,808 KiB`) | `+5.6 MiB` (`+3.3%`) |
| **Debug JIT — `RssAnon` (Private Heap)** | `27.6 MiB` (`28,244 KiB`) | `28.7 MiB` (`29,412 KiB`) | `+1.1 MiB` (`+4.1%`) |
| **Debug JIT — `PSS`** | `76.2 MiB` (`78,012 KiB`) | `80.7 MiB` (`82,588 KiB`) | `+4.5 MiB` (`+5.9%`) |
| **Release NativeAOT — Binary Size** | `17.88 MiB` (`18,748,184 B`) | `19.98 MiB` (`20,947,288 B`) | `+2.10 MiB` (`+11.7%`) |
| **Release NativeAOT — `VmRSS`** | `105.4 MiB` (`107,960 KiB`) | `109.3 MiB` (`111,912 KiB`) | `+3.9 MiB` (`+3.7%`) |
| **Release NativeAOT — `VmHWM` (Peak RSS)** | `132.5 MiB` (`135,696 KiB`) | `136.2 MiB` (`139,452 KiB`) | `+3.7 MiB` (`+2.8%`) |
| **Release NativeAOT — `RssAnon` / `Private_Dirty`** | `30.3 MiB` (`31,040 KiB`) | `32.5 MiB` (`33,244 KiB`) | `+2.2 MiB` (`+7.1%`) |
| **Release NativeAOT — `PSS`** | `63.9 MiB` (`65,483 KiB`) | `67.6 MiB` (`69,252 KiB`) | `+3.7 MiB` (`+5.8%`) |

The ~3.9–4.8 MiB total RSS (+1.1–2.2 MiB private heap) overhead comes directly from mapped Giral framework code pages (`RssFile` +1.8 MiB in NativeAOT) plus the new pre-registered `CommandRegistry` (29 commands), `Adw.NavigationView`, `DestinationSelector`, and `LifetimeScope`/`AsyncScope` infrastructure.

### Headless Broadway Runtime Verification (`G_DEBUG=fatal-criticals`)

Verified both `SilverScreen --smoke` (Debug JIT & Release NativeAOT) and a dedicated runtime verification harness exercising the live `MainWindow` under `gtk4-broadwayd` + `dbus-run-session`:

- **Startup & Shutdown:** Clean startup (`768 ms` Debug JIT / `~292 ms` NativeAOT) and clean shutdown with **0 unhandled Giral errors**, **0 teardown exceptions**, and **0 GTK criticals**.
- **Command Registry & Native `Adw.ShortcutsDialog`:** Verified all **29 commands** registered (`27` visible in overview) including all 20 pre-registered `player.*` commands before opening the player; **`0` conflicts** in both Shell and Player states; `AdwaitaShortcuts.CreateDialog` builds, presents, and closes cleanly.
- **Shortcut Remapping, Conflict Detection & Persistence:** Verified conflict detection (`GetConflicts(TogglePause, "m")` detects `player.toggle-mute`), successful remap (`TogglePause` → `"g"`) persisting to `shortcuts.json` and syncing `AppPreferences.Shortcuts`, `ClearShortcut`, and `ResetShortcut`.
- **Unified Actions & Dialogs:** Verified `win.toggle-queue` action toggling the queue sidebar and `PresentDialog<PreferencesDialog>` dynamically building and closing the Keybinds page without errors.
- **Navigation & Repeated View Lifecycle:** Verified switching all 4 primary tabs (`Home`, `Subscriptions`, `History`, `Library`) and **5 consecutive cycles** of `Search` → `Channel` → `GoBack` → `GoBack` (`ShowShellBackButton`, `BackTooltipText`, `CanGoBack`, zero stale callbacks or errors).
- **Lazy `EmbeddedPlayerView` & `ActiveOnly` Shortcuts:** Verified `player.toggle-pause` and `player.return-to-shell` report `IsShortcutActive == false` before entering Player, flip to `true` upon navigating to Player (`0` conflicts, shell `Escape` cleanly suspended), and return to `false` upon leaving Player.
- **Multi-Window Isolation:** Opened a second `MainWindow`, verified distinct `ShellNavigator` scopes with independent navigation state, and closed window 2 cleanly without affecting window 1.
- **Runtime Memory (`VmRSS`, Debug JIT under Broadway):** `205.0 MiB` after browsing/navigation cycles (`209,964 KiB`), `206.9 MiB` with `EmbeddedPlayerView` and all 13 child views mounted (`211,900 KiB`, **+1.9 MiB** delta).

### Untested Scenarios (Honest Limitations of Headless Environment)
The following scenarios could not be exercised in this headless Broadway sandbox and require manual testing on a live Wayland/X11 desktop session with network access:
- Live YouTube API network fetches, authenticated cookie session restore against an unlocked GNOME Keyring/KWallet Secret Service, and interactive WebKit `--auth` login flow.
- Real `libmpv` hardware-accelerated OpenGL video/audio playback, seeking, subtitle rendering, and SponsorBlock segments on a real GPU/compositor.
- Physical desktop keyboard/mouse interaction, Wayland MPRIS2 media keys, smooth 60/120 Hz scrolling feel with large thumbnail grids, and live `yt-dlp` downloads.

---

## 6. Assessment of Giral's Suitability for Real-World GTK4 / Libadwaita Applications

**Overall Verdict:** After resolving the 13 issues surfaced by this migration (`GIRAL-001`–`GIRAL-013`, culminating in `0.1.0-alpha.5`), **Giral is genuinely strong and well-suited for building substantial, NativeAOT-ready GTK4/Libadwaita desktop applications.**

### Strengths Demonstrated in SilverScreen
1. **Substantial Boilerplate Elimination (~2,122 net lines removed):** `AdwaitaApplication`, `[View]`/`[View(Composable = true)]`, `IFeatureScope`, `BindItems`, `FromAsync(...).LatestWins().Owned()`, `Observe(...)`, and `CommandRegistry` eliminated entire subsystems that SilverScreen previously had to maintain by hand.
2. **Real NativeAOT Friendliness:** Zero reflection, compile-time interceptor generation, clean `20 MB` Linux x64 NativeAOT binary with zero trim/AOT warnings and ~292 ms cold startup.
3. **First-Class Lifetimes & Composition:** Distinguishing `Lifetime` (view), `BindingLifetime` (recycled item / ViewModel), and `ActivationLifetime` (visible tab/player) prevented an entire class of stale-callback and leaked-shortcut bugs. `IFeatureScope` made the 13-child `EmbeddedPlayerView` dramatically cleaner than manual overlay wiring.
4. **Cohesive Command/Shortcut/Overview Pipeline:** Having `[Action]` metadata power buttons, menus, runtime conflict detection, customizable Keybinds, and native `Adw.ShortcutsDialog` from one declaration is a major ergonomic win over raw GTK/Gio.
5. **Fast Builds:** Clean Debug build (`9.70 s`) actually outperformed the pre-migration `XSTH.Blueprint.Helpers` baseline (`10.89 s`).

### Remaining Areas to Keep Watching in Giral
1. **Sibling Source-Generator Fragility:** Three of the trickiest issues (`GIRAL-010`, `GIRAL-012`, `GIRAL-013`) stemmed from Roslyn's parallel generator model (where `BindingGenerator` cannot see `ViewGenerator`'s generated widget properties directly and relies on speculative semantic binding and `CandidateSymbols` disambiguation). Continued regression test coverage for complex fluent chains on Blueprint-generated widgets will keep this rock-solid.
2. **Ecosystem Interop Testing:** Linux desktop apps routinely combine GTK with D-Bus generators (`Tmds.DBus.Generator`), JSON source generators, and P/Invoke (`LibraryImport`). Keeping `generator-interop-smoke.sh` in CI protects against future packaging regressions.
3. **Live Desktop Polish:** While Broadway verified structure, lifecycle, actions, commands, dialogs, and teardown under `G_DEBUG=fatal-criticals`, validating real Wayland/X11 focus edge cases (e.g., popover focus return, drag-and-drop visual previews, and `Adw.NavigationView` swipe-back sync with `ShellNavigator`) on a physical desktop remains an important next step before merging `experimental/giral`.
