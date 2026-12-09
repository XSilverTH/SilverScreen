# Giral Framework Feedback Log

This document records verified defects, missing framework capabilities, API ergonomics concerns, and build/packaging findings encountered while migrating SilverScreen to Giral on branch `experimental/giral`.

## Evaluated Giral Snapshot

- **Package IDs & Version:** `Giral` `0.1.0-alpha.2`, `Giral.Adwaita` `0.1.0-alpha.2` (upgraded from `0.1.0-alpha.1` @ `3633e175`)
- **Source Commit:** `db2d3d475934f29b8f9eca57b82b800a7dd2c9fa` (`Bump preview package version to 0.1.0-alpha.2 and update docs`)
- **Working Tree Note:** `../Giral` retained the two pre-existing unstaged modifications (`build/Giral.Blueprint.targets`, `tests/ide-smoke.sh`); the Giral repository was treated strictly as read-only and packages were copied into `./artifacts/giral-feed`.
- **Consumer Stack:** .NET SDK `11.0.100` (with `10.0.114` installed), `TargetFramework` `net11.0` (`runtime-async=on`, `PublishAot=true`, `TreatWarningsAsErrors=true`), GTK `4.24.2`, Libadwaita `1.10.0`, Blueprint `0.22.2`, `g-ir-compiler` `1.86.0`, Gir.Core `0.8.1`.

---

## Summary Index

| ID | Category | Priority | Status | Summary |
|---|---|---|---|---|
| [GIRAL-001](#giral-001) | Missing Feature & Bug | Critical | Resolved (`0.1.0-alpha.2`) | Command/shortcut metadata, discoverable registry, native `Adw.ShortcutsDialog`, remapping/conflict detection, menu-accel sync, and pipe-separated trigger bug |
| [GIRAL-002](#giral-002) | Missing Feature | High | Resolved (`0.1.0-alpha.2`) | Navigation host gaps: `Adw.ViewStack` icons & hidden pages, observable `DestinationSelector`, stack-clear / `CanGoBack` / transient pages in `NavigationController` |
| [GIRAL-003](#giral-003) | Missing Feature | High | Resolved (`0.1.0-alpha.2`) | No managed presenter/host for Blueprint-backed `View<Adw.Dialog>` / `View<Adw.PreferencesDialog>` views |
| [GIRAL-004](#giral-004) | Packaging / Build System | Medium | Resolved (`0.1.0-alpha.2`) | Default `Assets/**/*` `GiralAsset` glob is silently dropped when a consumer adds any additional `<GiralAsset>` (e.g. `Styles/**/*`) |
| [GIRAL-005](#giral-005) | Missing Feature | Medium | Resolved (`0.1.0-alpha.2`) | `PagedItems` / `BindItems.IncrementalLoading` only supports fixed-size integer offsets, not cursor/continuation-token or variable-size pages |
| [GIRAL-006](#giral-006) | API Design | Medium | Resolved (`0.1.0-alpha.2`) | `BindItems.AllowReorder` lacks drag-handle scoping, row drag icon, and before/after drop indicator hooks; `Toasts.Show` lacks action/priority builder overloads |
| [GIRAL-007](#giral-007) | Packaging / Tooling | Medium | Resolved (`0.1.0-alpha.2`) | Packing `Giral` from outside the Giral repo fails under .NET 11 SDK (`CS1705` in `Giral.Build`) unless invoked with Giral's `global.json` SDK 10 |
| [GIRAL-008](#giral-008) | API Design | Medium | Resolved (`0.1.0-alpha.2`) | `FilePicker` lacks `initialFolder` and `Gtk.FileFilter` support |
| [GIRAL-009](#giral-009) | API Design | Low | Resolved (`0.1.0-alpha.2`) | `WindowStateTracking` unconditionally persists and restores `Fullscreen` state |

---

## Issues

### GIRAL-001

- **ID:** `GIRAL-001`
- **Category:** Missing feature + verified correctness bug
- **Priority:** Critical
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** Complete command, action, menu, and keyboard shortcut subsystem redesign (`MainWindow`, `EmbeddedPlayerView`, `PreferencesDialog` Keybinds, and native `Adw.ShortcutsDialog` overview).
- **Expected behavior:**
  1. Commands/actions declared via `[Action]`, `ActionScope`, or `ApplicationBuilder.ConfigureActions` should be able to carry presentation metadata (human-readable title/description, category/section, default trigger(s), remappable key/id) from a single source of truth.
  2. Giral should provide a discoverable registry of registered commands and shortcuts (across `app.*`, `win.*`, and view/activation scopes) with observable accelerator changes, runtime remapping, and conflict detection.
  3. `Giral.Adwaita` should provide first-class integration with Libadwaita's native `Adw.ShortcutsDialog` (`Adw.ShortcutsSection` / `Adw.ShortcutsItem`, available in `GirCore.Adw-1` 0.8.1 / Libadwaita 1.8+) so applications can present a standard shortcuts dialog generated directly from registered command/shortcut metadata without duplicating definitions.
  4. Window/view action shortcuts should stay synchronized with menu accelerator labels without requiring consumers to duplicate accelerator strings in `MenuBuilder` or manually call `SetAccelsForAction`.
  5. Pipe-separated multi-trigger GTK strings (e.g. `"space|k"`, `"Left|j"`, `"<Control>r|k"`) should be validated and editing-guarded per alternative trigger, not on the raw combined string.
- **Actual behavior:**
  1. `ActionAttribute` (`src/Giral/Actions/ActionCommands.cs:9-53`), `ShortcutAttribute` (`ActionCommands.cs:61-76`), `ActionScope`, and `Shortcuts` have no `Title`/`Description`/`Category` metadata and no central discoverable registry.
  2. `Giral.Adwaita` has no `Adw.ShortcutsDialog` support at all.
  3. `Shortcuts` (`src/Giral/Actions/Shortcuts.cs`) has no `Changed` event, no conflict detection, and no application-wide remapping store integration.
  4. `ActionScope.CreateWidgetShortcutAttacher` (`src/Giral/Actions/ActionScope.cs:105-121`) attaches a `Gtk.ShortcutController` on the widget without syncing accelerators to `Gtk.Application.SetAccelsForAction` or menus, so menu items do not reflect remapped or widget-scoped shortcuts automatically.
  5. **Verified bug (`src/Giral/Actions/Shortcuts.cs:329-349`):** `IsBareAlphanumeric` runs `value.All(char.IsLetterOrDigit)` on the entire trigger string, and `HasNonShiftModifier` runs `trigger.Contains("<Control>")` on the entire string. Consequently:
     - `"space|k"` passes `IsBareAlphanumeric` even when `AllowBareKeys = false` because `'|'` is not alphanumeric.
     - `"<Control>r|k"` skips the editing guard under `ShortcutEditingPolicy.Auto` because the combined string contains `"<Control>"`, allowing bare `'k'` to fire while typing in a `Gtk.Editable` / `Gtk.TextView`.
- **Reproduction:**
  Independent minimal `net11.0` consumer referencing `Giral.Adwaita 0.1.0-alpha.1`:
  ```csharp
  // Inside MainWindow.OnInitialized():
  ViewShortcuts.Set("bare-single", "k", "win.noop");       // Throws ArgumentException (expected)
  ViewShortcuts.Set("bare-multi", "space|k", "win.noop");  // BUG: Accepted even with AllowBareKeys=false!
  ViewShortcuts.Set("mixed-multi", "<Control>r|k", "win.noop"); // BUG: HasNonShiftModifier()==true, disables editing guard for 'k'!
  ```
- **Evidence:**
  - Verified runtime execution under `gtk4-broadwayd` (`net11.0` + `Giral.Adwaita 0.1.0-alpha.1`):
    ```
    TEST1: REJECTED bare-single 'k' (Shortcut triggers must include an explicit modifier; bare alphanumerics can consume text input. (Parameter 'trigger'))
    TEST2: ACCEPTED bare-multi 'space|k' even with AllowBareKeys=false!
    TEST3: ACCEPTED mixed-multi '<Control>r|k'
    ```
  - Source inspection:
    - `../Giral/src/Giral/Actions/Shortcuts.cs:329-357` (`IsBareAlphanumeric`, `RequiresEditingGuard`, `HasNonShiftModifier`)
    - `../Giral/src/Giral/Actions/ActionCommands.cs:9-76` (`ActionAttribute`, `ShortcutAttribute`)
    - `../Giral/src/Giral/Actions/ActionScope.cs:105-121` (`CreateWidgetShortcutAttacher`)
    - Confirmed `Adw.ShortcutsDialog`, `Adw.ShortcutsSection`, `Adw.ShortcutsItem`, `Adw.ShortcutLabel` are present in `GirCore.Adw-1` `0.8.1`.
- **Framework responsibility:**
  Any non-trivial GTK4/Libadwaita desktop app needs a single source of truth for commands, their human-readable descriptions, categories, default/remapped accelerators, conflict detection, menu accelerator synchronization, and a native `Adw.ShortcutsDialog`. Giral already owns `[Action]`, `ActionScope`, `Shortcuts`, `MenuBuilder`, and `Giral.Adwaita`. Building a parallel command/shortcut registry inside SilverScreen would duplicate Giral's entire action/shortcut infrastructure.
- **Suggested resolution:**
  1. Fix `Shortcuts.IsBareAlphanumeric` and `RequiresEditingGuard` to split pipe-separated GTK triggers (`'|'`) and evaluate each alternative independently (and gate per-alternative activation or require `IgnoreWhenEditing` if any alternative is bare).
  2. Add optional presentation metadata to `[Action]` / `[Shortcut]` and `ActionScope` / `Shortcuts` (e.g., `Title`, `Subtitle`, `Category`, `ShortcutId` / `Remappable`).
  3. Introduce an application/window-level `CommandRegistry` / `ShortcutMap` (injectable via DI and exposed on `RunningApplication` / `ViewContext`) that tracks declared commands, current vs default triggers, raises observable change notifications, detects conflicts within overlapping scopes, and supports plugging in persistence (e.g. `IShortcutOverrideStore`).
  4. Sync active accelerators automatically with `Gtk.Application.SetAccelsForAction` / `MenuBuilder` where appropriate.
  5. Add `AdwaitaShortcuts` (e.g. `window.CreateShortcutsDialog(Context)` or `AdwaitaShortcuts.Present(parent, Context)`) in `Giral.Adwaita` that builds a native `Adw.ShortcutsDialog` with `Adw.ShortcutsSection` and `Adw.ShortcutsItem` directly from the registry.
- **Desired consumer experience:**
  ```csharp
  [Action("view.toggle-pause",
      Title = "Play / Pause",
      Category = "Playback",
      Shortcut = "space|k",
      ActiveOnly = true,
      AllowBareKeys = true)]
  private void TogglePause() => player.TogglePause();

  // In MainWindow:
  [Action("win.shortcuts", Title = "Keyboard Shortcuts", Category = "General", Shortcut = "<Control>question")]
  private void ShowShortcuts() => Root.PresentShortcutsDialog(Context);
  ```
- **Migration impact:** Blocks redesigning SilverScreen's keyboard shortcut subsystem, removing `PlayerShortcutController` / `PlayerShortcutWiring`, redesigning `PreferencesDialog`'s Keybinds page, and introducing the native `Adw.ShortcutsDialog`.

---

### GIRAL-002

- **ID:** `GIRAL-002`
- **Category:** Missing feature
- **Priority:** High
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** Shell navigation (`NavigationService`, `ShellNavigationHostView`, `NavigationBackButtonView`, `MainWindow`).
- **Expected behavior:**
  1. `AdwaitaViewStackHost` + `DestinationSelector` should support standard Libadwaita `Adw.ViewSwitcher` / `Adw.ViewSwitcherBar` destinations, including page icons (`Adw.ViewStack.AddTitledWithIcon`) and hidden non-tab pages (`Adw.ViewStackPage.Visible = false`, such as detail pages hosted in the same stack or pushed over it).
  2. `DestinationSelector` should expose observable selection state (`INotifyPropertyChanged` / `SelectionChanged` event) so header bars, refresh buttons, and bindings can react to the active destination.
  3. `NavigationController` should expose observable navigation state (`CanGoBack`, `CurrentPage`/`CurrentTitle`, `PreviousTitle`, `Changed` / `INotifyPropertyChanged`), support clearing/replacing the stack root (`ReplaceRootAsync` / `PopToRootAsync` when switching top-level destinations), and support transient/non-history destinations (such as a fullscreen Player view that returns to the previous page without remaining on the back stack).
- **Actual behavior:**
  1. `NavigationPage` (`src/Giral/Navigation/NavigationContracts.cs:13`) is `public sealed record NavigationPage(string Id, string Title, Gtk.Box Slot)` — no `IconName` or `Visible` property.
  2. `AdwaitaViewStackHost.Add` (`src/Giral.Adwaita/AdwaitaViewStackHost.cs:45`) only calls `_stack.AddTitled(page.Slot, page.Id, page.Title)` — icons cannot be set on `Adw.ViewStackPage`, nor can pages be hidden from `Adw.ViewSwitcher`.
  3. `DestinationSelector` (`src/Giral/Navigation/DestinationSelector.cs:35`) exposes `public string? SelectedId => selectedId;` with no change event and no `INotifyPropertyChanged`.
  4. `NavigationController` (`src/Giral/Navigation/NavigationController.cs:32-33`) exposes only `Depth` and `CurrentId` (no `INotifyPropertyChanged` or `Changed` event, no `CanGoBack`, no `PopToRootAsync`/`ReplaceRootAsync`, no transient push option, no previous-entry title inspection for contextual back-button tooltips).
- **Reproduction:**
  Attempting to wire SilverScreen's `Adw.ViewStack` + `Adw.ViewSwitcher` / `Adw.ViewSwitcherBar` with `ViewStack.CreateSelector(Context)`:
  ```csharp
  var selector = ViewStack.CreateSelector(Context);
  // Cannot specify "go-home-symbolic", "subscriptions-symbolic", etc. for Adw.ViewSwitcher tabs:
  selector.Register<HomeView>("home", "Home");
  // Cannot bind BackButton.Visible or RefreshButton state to selector.SelectedId (no INPC/event).
  ```
- **Evidence:**
  - `../Giral/src/Giral/Navigation/NavigationContracts.cs:13`
  - `../Giral/src/Giral.Adwaita/AdwaitaViewStackHost.cs:29-58`
  - `../Giral/src/Giral/Navigation/DestinationSelector.cs:35-77`
  - `../Giral/src/Giral/Navigation/NavigationController.cs:32-118`
- **Framework responsibility:**
  Top-level `Adw.ViewSwitcher` tabs with icons combined with pushed detail pages and back-button state binding is the canonical Libadwaita navigation pattern. Without icon/visibility support on `AdwaitaViewStackHost`, observable state on `DestinationSelector` and `NavigationController`, and stack-reset/transient navigation operations, consumers are forced to bypass Giral's navigation hosts and maintain a parallel `NavigationService`.
- **Suggested resolution:**
  1. Extend `NavigationPage` (or add a `NavigationDestinationOptions` parameter) with optional `IconName`, `VisibleInSwitcher` (default `true`), and `UseUnderline`; update `AdwaitaViewStackHost.Add` to call `AddTitledWithIcon` when `IconName` is set and configure `page.Visible`.
  2. Implement `INotifyPropertyChanged` (and/or `Navigated` / `SelectionChanged` events) on `DestinationSelector` (`SelectedId`) and `NavigationController` (`Depth`, `CanGoBack`, `CurrentId`, `CurrentTitle`, `PreviousTitle`).
  3. Add `PopToRootAsync()`, `ReplaceRootAsync(...)`, and an optional `addToHistory: bool = true` (or transient flag) on `NavigationController.PushAsync`.
- **Desired consumer experience:**
  ```csharp
  var selector = ShellViewStack.CreateSelector(Context);
  selector.Register<HomeView>("home", "Home", iconName: "go-home-symbolic");
  selector.Register<SubscriptionsView>("subscriptions", "Subscriptions", iconName: "subscriptions-symbolic");
  selector.Register<HistoryView>("history", "History", iconName: "document-open-recent-symbolic");
  selector.Register<LibraryView>("library", "Library", iconName: "folder-download-symbolic");

  // And for pushed detail pages (Channel, Search) on an Adw.NavigationView wrapping the shell:
  Bind(BackButton, b => b.Visible).From(navigation, n => n.CanGoBack);
  Bind(BackButton, b => b.TooltipText).From(navigation, n => $"Back to {n.PreviousTitle}");
  ```
- **Migration impact:** Blocks replacing SilverScreen's `NavigationService` and `ShellNavigationHostView` with Giral's `DestinationSelector` + `NavigationController`.

---

### GIRAL-003

- **ID:** `GIRAL-003`
- **Category:** Missing feature
- **Priority:** High
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** Presenting Blueprint-backed Libadwaita dialogs (`PreferencesDialog : View<Adw.PreferencesDialog>`, `DownloadOptionsDialog : View<Adw.Dialog>`).
- **Expected behavior:**
  `Giral.Adwaita` should provide a managed dialog presenter (analogous to `View.OpenWindow<TWindow>()` and `AdwaitaDialogs`) that constructs a DI-backed `View<Adw.Dialog>` / `View<Adw.PreferencesDialog>`, attaches a child `ViewContext` (respecting `IFeatureScope` and contextual parameters via `ViewContext.With<T>()`), presents it on a parent `Gtk.Widget`, activates it, and automatically deactivates/retires/disposes it when `Adw.Dialog.OnClosed` fires (or when the parent lifetime retires), optionally returning a typed `Task<DialogResult<TResult>>`.
- **Actual behavior:**
  `OpenWindow<TWindow>()` (`src/Giral/Views/View.cs:101-109`) only supports `IWindowSource` (`Gtk.Window`). `AdwaitaDialogs` (`src/Giral.Adwaita/AdwaitaDialogs.cs`) only supports `Adw.AlertDialog`. There is no managed hosting API for `Adw.Dialog` / `Adw.PreferencesDialog` views, forcing every consumer to manually create a child `LifetimeScope`, call `AttachContext`, `CreateWidget`, `Activate`, wire a clearable `OnClosed` signal relay, call `ForceClose` on parent retirement, and drain `DisposeAsync`.
- **Reproduction:**
  Any Libadwaita app with `[View] sealed partial class PreferencesDialog : View<Adw.PreferencesDialog>` or `[View] sealed partial class DownloadOptionsDialog : View<Adw.Dialog>` has no Giral API to present it safely.
- **Evidence:**
  - `../Giral/src/Giral.Adwaita/` file list contains only `AdwaitaApplication`, `AdwaitaDialogs` (`Adw.AlertDialog`), `AdwaitaItems`, `AdwaitaNavigationHost`, `AdwaitaSelection`, `AdwaitaTabHost`, `AdwaitaViewStackHost`, `Appearance`, `Toasts`.
  - `../Giral/src/Giral/Views/View.cs:101-109` (`OpenWindow` constrains `TWindow : IWindowSource`).
- **Framework responsibility:**
  `Adw.Dialog` and `Adw.PreferencesDialog` (introduced in Libadwaita 1.5, replacing `Gtk.Window`-based dialogs) are the primary dialog primitives in modern Libadwaita applications. Managing their child `ViewContext`, activation, `OnClosed` retirement, and parent-lifetime force-close is identical in responsibility to `ManagedWindowHost` and `AdwaitaDialogs`.
- **Suggested resolution:**
  Add `PresentDialog<TDialog>(...)` / `ShowDialogAsync<TDialog, TResult>(...)` extensions in `Giral.Adwaita` (on `Gtk.Widget` / `View<TRoot>` or `AdwaitaDialogs`) supporting `View<Adw.Dialog>` (and subclasses like `Adw.PreferencesDialog`), `IFeatureScope`, contextual parameters, and `DialogTicket<TResult>` (mirroring `NavigationTicket<TResult>`).
- **Desired consumer experience:**
  ```csharp
  [Action("win.preferences", Shortcut = "<Control>comma")]
  private void OpenPreferences() => Root.PresentDialog<PreferencesDialog>(Context);

  var result = await Root.ShowDialogAsync<DownloadOptionsDialog, DownloadRequest, DownloadOptions>(Context, request);
  ```
- **Migration impact:** Blocks cleanly hosting `PreferencesDialog` and `DownloadOptionsDialog` without writing custom `Adw.Dialog` lifecycle plumbing inside SilverScreen.

---

### GIRAL-004

- **ID:** `GIRAL-004`
- **Category:** Packaging / Build System
- **Priority:** Medium
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** Application GResource packaging (`Assets/*` icons + `Styles/*.css` stylesheets).
- **Expected behavior:**
  Adding custom asset globs (such as `<GiralAsset Include="Styles/**/*" />`) in a consumer `.csproj` should append to Giral's default `Assets/**/*` discovery (or opt-out explicitly via a boolean property like `<GiralEnableDefaultAssets>false</GiralEnableDefaultAssets>`), matching standard .NET SDK default-item semantics (`EnableDefaultContentItems`, etc.).
- **Actual behavior:**
  In `build/Giral.Blueprint.targets:59-61`:
  ```xml
  <GiralAsset Include="Assets/**/*"
              Exclude="..."
              Condition="'@(GiralAsset)' == ''" />
  ```
  Because the condition checks `'@(GiralAsset)' == ''`, adding `<GiralAsset Include="Styles/**/*" />` in a consumer `.csproj` silently disables `Assets/**/*` inclusion, causing missing icon/asset resources at runtime unless the consumer manually duplicates `<GiralAsset Include="Assets/**/*" />`.
- **Reproduction:**
  In a consumer project with `Assets/icon.svg` and `Styles/main.css`, add `<GiralAsset Include="Styles/**/*" />` and inspect `dotnet msbuild -t:GiralDescribeBlueprint` — `Assets/icon.svg` is missing from `Giral.gresource`.
- **Evidence:**
  - `../Giral/build/Giral.Blueprint.targets:59-61`
- **Framework responsibility:**
  MSBuild default-item conventions belong in Giral's build targets so consumers don't hit subtle footguns when adding a second asset folder.
- **Suggested resolution:**
  Guard the default `Assets/**/*` include with `Condition="'$(GiralEnableDefaultAssets)' != 'false'"` (defaulting to `true`) and exclude already-included `@(GiralAsset)` items, matching how `GiralBlueprintFile` / `.NET SDK` default items behave.
- **Desired consumer experience:**
  ```xml
  <ItemGroup>
    <GiralAsset Include="Styles/**/*" />
  </ItemGroup>
  ```
- **Migration impact:** Non-blocking; SilverScreen can explicitly include both `Assets/**/*` and `Styles/**/*` in `<GiralAsset>` for now.

---

### GIRAL-005

- **ID:** `GIRAL-005`
- **Category:** Missing feature
- **Priority:** Medium
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** Infinite-scrolling feeds (`VideoListView` for Home/Search/Subscriptions/Channel/History) and paginated comments (`CommentsView`).
- **Expected behavior:**
  `PagedItems` / `BindItems.IncrementalLoading` should support cursor/continuation-token pagination (where each page returns a next-page token and a server-determined number of items, which may exceed or fall short of a requested batch size) and allow refreshing/snapshot-restoration without invalidating the collection model.
- **Actual behavior:**
  1. `PagedItems<T, TKey>` (`src/Giral/Collections/PagedItems.cs:35,139-151`) and `ItemsBinding.PagedRunner` (`src/Giral/Collections/ItemsBinding.cs:771,877-892`) only accept `Func<int offset, int pageSize, CancellationToken, Task<PagedItemsPage<T>>>`.
  2. `Publish` throws `InvalidOperationException("A fetched page cannot exceed the configured page size.")` if a backend returns more items than `pageSize` (common with YouTube continuation pages).
  3. `Publish` stops paging (`hasMore = false`) whenever `page.Items.Count == 0` even if `page.HasMore == true` (which happens when a page of YouTube Shorts is filtered out client-side while a valid continuation token remains).
  4. `PagedItems.Publish` throws `InvalidOperationException("The collection model changed while paging.")` if items are modified/filtered/restored externally.
- **Reproduction:**
  Return a `PagedItemsPage<T>` with 25 items when `pageSize` is 20, or return 0 filtered items with `HasMore = true`.
- **Evidence:**
  - `../Giral/src/Giral/Collections/PagedItems.cs:139-151`
  - `../Giral/src/Giral/Collections/ItemsBinding.cs:877-892`
- **Framework responsibility:**
  Real-world web APIs (YouTube, GitHub, GraphQL Relay, Mastodon, etc.) predominantly use opaque cursor/continuation tokens and variable page sizes rather than SQL-style integer offsets.
- **Suggested resolution:**
  Add a cursor-based overload `IncrementalLoading<TCursor>(Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch, ...)` alongside offset-based paging, remove the strict `page.Items.Count > pageSize` throw for cursor pages, and allow empty filtered pages to continue when a non-null next cursor is returned (with a safeguard against consecutive empty-page loops).
- **Desired consumer experience:**
  ```csharp
  BindItems(VideoGrid)
      .IncrementalLoading<string>(ViewModel.FetchNextPageAsync, prefetchThreshold: 12)
      .Key(v => v.Id)
      .Template<VideoCardView>();
  ```
- **Migration impact:** Non-blocking for basic `BindItems` adoption (SilverScreen can bind `BindItems(...).ItemsSource(vm => vm.Videos).Key(v => v.Id).Template<VideoCardView>()` over its existing domain `PagedFeedEngine`), but prevents replacing `PagedFeedEngine`'s scroll-trigger/loading-state plumbing with Giral's `IncrementalLoading`.

---

### GIRAL-006

- **ID:** `GIRAL-006`
- **Category:** API design / Missing ergonomics
- **Priority:** Medium
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** Queue drag-and-drop reordering (`QueueView` / `QueueItemRowView`) and Toast notifications (`NotificationService` / `Toasts`).
- **Expected behavior:**
  1. `BindItems.AllowReorder(...)` should allow specifying a drag-handle widget inside the item view (e.g. a grip icon rather than dragging from anywhere on the row), optionally use a `WidgetPaintable` drag preview, and apply drop-before / drop-after CSS classes (or callbacks) during hover so users see insertion position feedback.
  2. `Toasts.Show(...)` should offer an overload accepting button label + action/callback, priority (`Adw.ToastPriority`), or a configuration callback (`Action<Adw.Toast>`) executed *before* `overlay.AddToast(toast)` is called.
- **Actual behavior:**
  1. `ItemsBinding.ConfigureItemDragDrop` (`src/Giral/Collections/ItemsBinding.cs:597-632`) attaches `Gtk.DragSource` unconditionally to the item's root widget, sets no drag icon, and wires only `OnDrop` (no `OnMotion`/`OnLeave` drop-before/drop-after indicator, and swaps to target index without distinguishing top/bottom half of target row).
  2. `Toasts.Show(string title, uint timeout = 5)` (`src/Giral.Adwaita/Toasts.cs:19-42`) immediately calls `overlay.AddToast(toast)` before returning `toast`, so callers cannot configure `ButtonLabel`, `ActionName`, `Priority`, or `UseMarkup` prior to presentation.
- **Evidence:**
  - `../Giral/src/Giral/Collections/ItemsBinding.cs:597-632`
  - `../Giral/src/Giral.Adwaita/Toasts.cs:19-42`
- **Framework responsibility:**
  List drag-reordering UX (grip handles, drop indicators) and configured Adwaita toasts (with undo/retry action buttons) are standard GTK4/Libadwaita UI patterns.
- **Suggested resolution:**
  1. Add `ReorderOptions` / `IDragHandleProvider` (or `ItemContext.SetDragHandle(Gtk.Widget)`) and built-in `drop-before`/`drop-after` CSS class toggling with midpoint insertion calculation in `ItemsBinding`.
  2. Add `Toasts.Show(string title, uint timeout = 5, Action<Adw.Toast>? configure = null)` (or `ToastOptions`).
- **Desired consumer experience:**
  ```csharp
  // In QueueItemRowView.OnInitialized():
  ItemContext?.SetDragHandle(GripIcon);

  // Toasts:
  Toasts.Show("Removed from queue", configure: t => { t.ButtonLabel = "Undo"; t.ActionName = "win.undo-queue"; });
  ```
- **Migration impact:** Non-blocking for basic `Toasts` (SilverScreen's current toasts are mostly title-only) and `QueueView` (`BindItems` works for row virtualization & recycling; drag-handle UX can be evaluated once we reach the Queue slice).

---

### GIRAL-007

- **ID:** `GIRAL-007`
- **Category:** Packaging / Tooling
- **Priority:** Medium
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** Building local NuGet packages of Giral on machines where .NET 11 SDK is installed alongside .NET 10 SDK.
- **Expected behavior:**
  Running `dotnet pack ../Giral/src/Giral/Giral.csproj -c Release -o <feed>` from a sibling directory should either succeed cleanly or document clearly that `dotnet pack` must be run with the Giral repository as the working directory so `global.json` pins SDK 10.
- **Actual behavior:**
  When invoked from outside `../Giral` with .NET 11 SDK (`11.0.100`) active, `Giral.Build.csproj` fails to compile with `CS1705` (`Microsoft.Build.Framework` / `Microsoft.Build.Utilities.Core` from SDK 11 reference `System.Runtime 11.0.0.0` while `Giral.Build` targets `net10.0`). Invoking `dotnet pack` from inside `../Giral` (picking up `global.json` SDK `10.0.114`) succeeds cleanly, and the resulting `Giral.0.1.0-alpha.1.nupkg` builds `net11.0` consumers cleanly with 0 warnings.
- **Reproduction:**
  On a machine with SDK 11.0.100 and 10.0.114 installed:
  ```sh
  dotnet pack ../Giral/src/Giral/Giral.csproj -c Release -o ./artifacts/giral-feed
  # Fails with CS1705 in Giral.Build.csproj
  (cd ../Giral && dotnet pack src/Giral/Giral.csproj -c Release -o "$PWD/artifacts/giral-feed")
  # Succeeds cleanly
  ```
- **Evidence:**
  Observed compiler errors:
  `CSC : error CS1705: Assembly 'Microsoft.Build.Framework' ... uses 'System.Runtime, Version=11.0.0.0' which has a higher version than referenced assembly 'System.Runtime' ... '10.0.0.0' [Giral.Build.csproj]`.
- **Framework responsibility:**
  MSBuild task assemblies (`Giral.Build`) should reference `Microsoft.Build.Framework` / `Microsoft.Build.Utilities.Core` via NuGet packages with `PrivateAssets="all"` (pinned to a compatible version) rather than implicit SDK assemblies, so `Giral.Build` builds reliably under newer .NET SDKs too.
- **Suggested resolution:**
  Reference `Microsoft.Build.Framework` and `Microsoft.Build.Utilities.Core` NuGet packages (`ExcludeAssets="runtime"`, `PrivateAssets="all"`) in `Giral.Build.csproj` (standard MSBuild custom task best practice).
- **Migration impact:** Non-blocking (packing from inside `../Giral` works cleanly, and consuming the resulting `.nupkg` under .NET 11 SDK works with 0 warnings/errors).

---

### GIRAL-008

- **ID:** `GIRAL-008`
- **Category:** API Design
- **Priority:** Medium
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** File/folder pickers in `PreferencesDialog` (picking `yt-dlp`/`mpv` executable, choosing Library folder) and `DownloadOptionsDialog` (choosing custom download folder).
- **Expected behavior:**
  `FilePicker.OpenAsync` and `FilePicker.SelectFolderAsync` should allow specifying an optional `initialFolder` (path or `Gio.File`), `acceptLabel`, and optional `Gtk.FileFilter`s (all natively supported by `Gtk.FileDialog`).
- **Actual behavior:**
  `FilePicker` (`src/Giral/Desktop/FilePicker.cs:15-59`) only exposes `(string? title = null, CancellationToken token = default)`. There is no parameter or options record for `InitialFolder`, `InitialName` (only on `SaveAsync`), or filters.
- **Evidence:**
  - `../Giral/src/Giral/Desktop/FilePicker.cs:15-59`
- **Framework responsibility:**
  Opening a folder picker pre-positioned at the user's currently configured directory (e.g., Library folder or Download folder) is basic desktop UX and a single property (`dialog.InitialFolder`) on `Gtk.FileDialog`.
- **Suggested resolution:**
  Add optional `string? initialFolder = null` / `FilePickerOptions` (supporting `Title`, `InitialFolder`, `AcceptLabel`, `Filters`) to `FilePicker.OpenAsync`, `SaveAsync`, and `SelectFolderAsync`.
- **Desired consumer experience:**
  ```csharp
  var folder = await Files.SelectFolderAsync("Select Library Folder", initialFolder: currentFolder, token);
  ```
- **Migration impact:** Non-blocking (SilverScreen can still migrate from deprecated `Gtk.FileChooserNative` to `FilePicker`, losing initial-folder pre-positioning until added to Giral, or report the UX regression).

---

### GIRAL-009

- **ID:** `GIRAL-009`
- **Category:** API Design
- **Priority:** Low
- **Status:** Resolved in `0.1.0-alpha.2` (verified in SilverScreen migration)
- **Affected functionality:** `MainWindow` window state persistence (`WindowWidth`, `WindowHeight`, `WindowMaximized`).
- **Expected behavior:**
  `WindowStateTracking.Attach` should allow opting out of persisting/restoring `Fullscreen` state (e.g. `trackFullscreen: false`), since media players commonly enter fullscreen transiently during playback without wanting the app to reopen in fullscreen on next launch.
- **Actual behavior:**
  `WindowStateTracking` (`src/Giral/Desktop/WindowState.cs:179-183,256`) unconditionally restores `state.Fullscreen` and passes `fullscreen` to `IWindowStateStore.Save`.
- **Evidence:**
  - `../Giral/src/Giral/Desktop/WindowState.cs:179-183,256`
- **Framework responsibility:**
  Minor ergonomics improvement on `WindowStateTracking.Attach`.
- **Suggested resolution:**
  Add an optional `WindowStateOptions(bool TrackFullscreen = true, bool TrackMaximized = true)` parameter to `WindowStateTracking.Attach` / `View.TrackWindowState`.
- **Desired consumer experience:**
  ```csharp
  TrackWindowState(windowStateStore, "main", new WindowStateOptions(TrackFullscreen: false));
  ```
- **Migration impact:** Non-blocking; SilverScreen's `PreferencesWindowStateStore : IWindowStateStore` can cleanly omit `Fullscreen` when mapping to/from `AppPreferences`.
