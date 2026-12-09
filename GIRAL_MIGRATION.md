# SilverScreen → Giral Experimental Migration Plan

This is a living architectural document for migrating SilverScreen to [Giral](../Giral) on branch `experimental/giral`.

## Target Framework & Evaluated Package

- **Branch:** `experimental/giral` (branched from `master` at `e603cd4`)
- **Giral Version:** `0.1.0-alpha.2` (`Giral`, `Giral.Adwaita`)
- **Giral Source Commit:** `db2d3d475934f29b8f9eca57b82b800a7dd2c9fa`
- **Local NuGet Feed:** `./artifacts/giral-feed` (configured via [nuget.config](nuget.config))

## Baseline Metrics (Pre-Migration, `master` @ `e603cd4`)

- **Unit Tests:** `792 passed, 0 failed, 0 skipped` (`545 ms` test execution, `6.2 s` full solution build + test)
- **Blueprint Views:** 50 `.blp` files across Account (4), Browsing (13), Downloads (4), Player & Comments (16), Preferences (1), Queue (2), Shell & Header (10)
- **Build Baseline (`SilverScreen.App`, Debug):** Clean (`--no-incremental`): `10.89 s` (`11.15 s` wall); Incremental (no-op): `1.08 s` (`1.27 s` wall)

---

## Comprehensive Architecture Audit & Classification

### 1. Infrastructure Giral Replaces (Remove from SilverScreen)

| Existing SilverScreen System | Files / Pattern | Giral Replacement |
|---|---|---|
| Application hosting, startup, single-instance guard, service lifetime | `Shell/App.cs`, `Shell/ApplicationLifetime.cs` (`ActivationWindowGuard`, `ApplicationServiceLifetime`), `Program.cs` GTK boilerplate | `AdwaitaApplication.CreateBuilder`, `UseMetadata`, `UseCss`, `UseIconPath`, `UseStartup`, `UseShutdown`, `UseErrorHandling`, `UseCommandLine` (adds secondary-launch CLI query forwarding!), `UseMainWindow<MainWindow>()`, `RunningApplication.RequestStop()` |
| Blueprint build pipeline, GResource registration, view base classes | `XSTH.Blueprint.Helpers` (`ViewBase<T>`, `WindowBase<T>`, `GResourceHelper`, `DisposeScope`, `BindingScope<T>`) | `Giral` package (`Giral.Blueprint.targets`, `[View]`, `View<TRoot>`, `View<TRoot, TViewModel>`, `Window<TRoot>`, generated PascalCase members & clearable signal relays) |
| UI-thread dispatching | `Player/GtkUiDispatch.cs`, scattered `GLib.Functions.IdleAdd`, `ApplicationServices.DispatchToMainThread` | `IUiDispatcher`, `Async.Post` / `Async.InvokeAsync`, automatic UI marshaling in `Bind(...)` |
| Timers, idle callbacks, debouncing, ad-hoc CTS/generation guards | `Lifetime.Timeout` / `Lifetime.Idle`, `Task.Delay(200)` in `SearchPopoverView`, manual `_evaluationGeneration` / `_bindingGeneration` / `_cts` | `Async` / `ViewAsync` / `ActivationAsync` (`ScopedOperation` LatestWins/Exclusive/Sequential, `Debounce`, `Throttle`, `Delay`, `Repeat`, `Idle`, `Frames`), `Bind(...).FromAsync(...).LatestWins().Owned()` |
| Reactive bindings & preferences form sync | `BindingScope<TViewModel>`, manual `OnRowNotify`/`_updating` flags, manual `ComboRow`/`DropDown` index plumbing (`VideoQualityChoices`) | `Bind(widget, w => w.Prop).From(...)` (one-way, two-way, multi-value, `.Debounce()`, `.FromAsync()`, `Adw.ComboRow.AsEnum`/`AsSelection`, `Gtk.DropDown.AsEnum`/`AsSelection`) |
| Virtualized & eager collections, manual recycling & reconciliation | `Gtk.StringList` + `NoSelection` + `SignalListItemFactory` + `ConditionalWeakTable`/`Dictionary` + hand-written prefix/suffix splice diffing in `VideoListView`, `SubscriptionsChannelBarView`, `QueueView`, `LibraryView`, `CommentsView`; manual `Gtk.Box` diffing for active downloads; manual `Gtk.ListBox` rebuild in `SearchPopoverView`; manual `Adw.WrapBox` / `Adw.PreferencesGroup` rebuilding | `BindItems(...)` over `Gtk.GridView`, `Gtk.ListView`, `Gtk.Box`, `Gtk.ListBox`, `Adw.WrapBox`, `Adw.PreferencesGroup` with `.Key(...)`, `.Filter(...)`, `.Template<TView>()`, `.Action(...)`, `.PreserveScroll()`, `ItemContext<T>`, and automatic `BindingLifetime` recycling |
| Manual child-view mounting, ViewModel forwarding & player overlay assembly | `Player/PlayerOverlayComposer.cs`, manual `Lifetime.Own` + `host.Append(child.Widget)` in `ChannelView`, `ChannelHeaderView`, `SubscriptionsView`, `VideoCardView`, `AccountPopoverView`, `MainWindow` | Declarative `[View(Composable = true)]` Blueprint `ViewHost`s (with `lazy: true` for `EmbeddedPlayerView` and lazy stack pages) + `IFeatureScope` on `EmbeddedPlayerView` (and `ChannelView` / `SubscriptionsView` where appropriate) for feature-scoped DI sharing |
| Manual Gio action factories & dynamic menu rebuilding | `Common/SimpleActionFactory.cs`, repetitive `SimpleActionGroup` + `Gio.Menu` construction in `VideoCardContextMenu`, `LibraryItemCardView`, `SubscriptionsChannelContextMenu`, `QueueItemRowView`, `DownloadActionHelper` | `[Action]`, `Actions` / `ActionsFor`, `ActionScope.Add`/`AddToggle`/`AddStateful`/`AddAsync`, `NativeMenu` / `MenuBuilder`, `BindMenu` / `BindMenuItems`, `ItemContext.Actions` |
| Desktop integration plumbing | Deprecated `Gtk.FileChooserNative`, manual `Adw.AlertDialog` wiring, `Shell/Notifications/NotificationService.cs` `IdleAdd` toast glue, direct `Gdk.Display.GetDefault().GetClipboard()`, direct `Gtk.UriLauncher`, `App.ApplyTheme`, manual window geometry save/restore in `MainWindow` | `FilePicker` (`Files`), `AdwaitaDialogs` (`CreateDialogs`), `Toasts` (`CreateToasts`), `TextClipboard` (`Clipboard`), `UriLauncher` (`Launcher`), `Appearance`, `WindowStateTracking` (`TrackWindowState` with `PreferencesWindowStateStore : IWindowStateStore`) |

### 2. Application-Specific Functionality That Remains in SilverScreen

- **`SilverScreen.Core` & `SilverScreen.Infrastructure` domain services:** YouTube API integration, feeds, search, suggestions, channels, subscriptions, history, comments, SponsorBlock, ReturnYouTubeDislike, playback telemetry/progress, download queue & local library (`yt-dlp`), external `mpv` playback, Discord Rich Presence, Secret Service cookie store, thumbnail HTTP/disk cache, `FilePreferencesService`, `YouTubeRichText` / `YouTubeSocialLinkParser`, `DiagnosticSanitizer`.
- **Native `libmpv` & OpenGL rendering lifecycle:** `LibMpvNative` (`setlocale(LC_NUMERIC, "C")`, `libmpv`/`libepoxy`/Wayland/X11 display handle interop), `LibMpvPlayer` (command/event pumps, `GCHandle` render callback, strict shutdown ordering), `PlayerSurfaceView` (`Gtk.GraphicsOffload` + `Gtk.GLArea` `MakeCurrent`/`InitializeRenderer`/`Render`/`ShutdownRenderer`).
- **Native WebKit auth helper:** `Auth/auth.c` + `--auth` early fast-path in `Program.cs` + `NativeAuthService`.
- **D-Bus MPRIS2 & desktop idle inhibition:** `Dbus/*.xml` (`Tmds.DBus.Generator`) + `DesktopMediaIntegration`.
- **Application-specific custom drawing & rich text:** `PlayerStreamDelayController` (Cairo countdown pill), `PlayerSponsorBlockController` (timeline segment DrawingArea), `CommentRowView` (Cairo thread tree gutter & long-comment clip animation), `RichTextViewController` (inline social-link pill chips in `Gtk.TextView`), `PlayerChapterOverlay`, `PlayerCueGeometry`.
- **Scaled pixbuf decoding:** `ImagePixbufLoader` + `NativeMemoryPressure` (invoked through Giral's `FromAsync(...).LatestWins().Owned()` so Giral handles cancellation, staleness, and texture disposal).

### 3. Framework Gaps Resolved in `0.1.0-alpha.2` (Tracked in `GIRAL_FEEDBACK.md`)

All 9 initially reported framework issues (`GIRAL-001` through `GIRAL-009`) were resolved in `Giral` `0.1.0-alpha.2` (`db2d3d47`), unblocking the complete Giral-native redesign of commands/shortcuts (`CommandRegistry` + `Adw.ShortcutsDialog`), navigation (`DestinationSelector` + `NavigationController` + `NavigationDestinationOptions`), managed dialogs (`PresentDialog`/`ShowDialogAsync`), cursor pagination (`CursorPagedItems`), drag-handle reordering (`ItemContext.SetDragHandle` + `ReorderOptions`), configurable toasts (`ToastOptions`), `FilePicker` options, and `WindowStateOptions.WithoutFullscreen`. New issues discovered during implementation will be appended as `GIRAL-010+`.

---

## Vertical-Slice Migration Plan

1. **Slice 0 — Feed, Audit & Feedback Baseline (Complete):**
   - Configure `nuget.config` for local Giral feed (`./artifacts/giral-feed`).
   - Record baseline build/test metrics, architecture classification (`GIRAL_MIGRATION.md`), and verified framework blockers (`GIRAL_FEEDBACK.md`).
2. **Slice 1 — Package Switch, Application Hosting & Core Shell:**
   - Replace `XSTH.Blueprint.Helpers` with `Giral` + `Giral.Adwaita` (`0.1.0-alpha.1`).
   - Rewrite `Program.cs` around `AdwaitaApplication.CreateBuilder` (removing `App.cs`, `ApplicationLifetime.cs`, `GtkUiDispatch.cs`, `SimpleActionFactory.cs`).
   - Adopt `Appearance`, `WindowStateTracking` (`PreferencesWindowStateStore`), `Toasts`, `AdwaitaDialogs`, `Clipboard`, `Launcher`, `FilePicker`.
3. **Slice 2 — Account & Header Views:**
   - Migrate `AccountPopoverView` (with composable lazy children), `AccountSignedInCardView` (`FromAsync().Owned()` avatar), `AccountStatusPageView`, `AccountManualSessionEditorView`, and all 6 `Shell/Header/*` views using `Bind(...)`, `Async`, and `[Action]`.
4. **Slice 3 — Browsing, Search, Channel & Subscriptions:**
   - Migrate `VideoListView` to `BindItems(VideoListGrid).ItemsSource(...).Key(v => v.Id).Template<VideoCardView>()`, eliminating manual `StringList`/`ConditionalWeakTable`/prefix-suffix splice diffing.
   - Migrate `VideoCardView` (declarative composition of thumbnail + metadata), `VideoCardThumbnailView` (`FromAsync().LatestWins().Owned()`), `VideoCardMetadataView`, `VideoCardContextMenu` (`BindMenu` + `ItemActions`).
   - Migrate `SearchPopoverView` (`Bind(...).Debounce(200ms)` + `BindItems` on `Gtk.ListBox`).
   - Migrate `ChannelView` + subviews and `SubscriptionsView` + horizontal `BindItems` `SubscriptionsChannelBarView`.
5. **Slice 4 — Queue & Downloads / Library:**
   - Migrate `QueueView` & `QueueItemRowView` to `BindItems` + `ItemContext` + `ItemActions`.
   - Migrate `LibraryView` (`BindItems` on both `Gtk.Box` active downloads and `Gtk.GridView` offline library), `LibraryItemCardView` (`AdwaitaDialogs` + `Launcher` + `FromAsync().Owned()`), `DownloadJobRowView`, and `DownloadOptionsDialog` (awaiting `GIRAL-003` for managed dialog presentation).
6. **Slice 5 — Preferences Form:**
   - Migrate `PreferencesDialog` to two-way `Bind(...)`, `Adw.ComboRow.AsEnum`/`AsSelection`, `FromAsync` executable validation, `BindItems` on `Adw.PreferencesGroup` for download presets, and `FilePicker`. (Keybinds page redesign awaits `GIRAL-001`; managed dialog hosting awaits `GIRAL-003`.)
7. **Slice 6 — Player Composition (`IFeatureScope`) & Comments:**
   - Redesign `EmbeddedPlayerView` with `IFeatureScope` sharing `PlaybackSession`, `LibMpvPlayer`, `PlayerOsdController`, and `PlayerChromeController` via constructor DI across all declaratively composed `[View(Composable = true)]` overlay views (`PlayerSurfaceView`, `PlayerLoadingView`, `PlayerErrorView`, `PlayerHeaderBarView`, `PlayerCenterControlsView`, `PlayerControlsBarView`, `PlayerReactionsView`, `PlayerTimelineView`, `PlayerStatsView`, `PlayerInfoPanelView`, `PlayerCommentsCueView`, `PlayerPromptStackView`, `PlayerOsdView`).
   - Remove `PlayerOverlayComposer` manual mounting boilerplate.
   - Migrate `CommentsView` & `CommentRowView` to `BindItems` + `FromAsync().Owned()`.
   - Unify playback controls/menus onto Giral `[Action]` / `Actions`.
8. **Slice 7 — Command & Shortcut Redesign + Native `Adw.ShortcutsDialog` (*Blocked on `GIRAL-001`*):**
   - Replace `PlayerShortcutController`, `PlayerShortcutWiring`, and custom Keybinds UI with Giral's unified command/shortcut registry + native `Adw.ShortcutsDialog` + conflict-checked remapping.
9. **Slice 8 — Shell Navigation Redesign (*Blocked on `GIRAL-002`*):**
   - Replace `NavigationService` and `ShellNavigationHostView`'s custom stack/caching machinery with Giral's `DestinationSelector` (`Adw.ViewStack`) + `NavigationController`.
10. **Slice 9 — Verification, Performance & NativeAOT:**
    - Full unit test suite, Broadway headless runtime verification, NativeAOT publish + execution, memory/scrolling/navigation comparison against baseline, final deliverables review.
