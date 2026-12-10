# Giral Framework Feedback Log

This document records verified defects, missing framework capabilities, API ergonomics concerns, and build/packaging findings encountered while migrating SilverScreen to Giral on branch `experimental/giral`.

## Evaluated Giral Snapshot

- **Package IDs & Version:** `Giral` `0.1.0-alpha.8`, `Giral.Adwaita` `0.1.0-alpha.8` (evaluated across `0.1.0-alpha.1` → `0.1.0-alpha.8`)
- **Source Commit:** `0f7eed2` (`Bump preview package version to 0.1.0-alpha.8`, following `f29abc6` `Use CollectionRow GType when preparing reorder drag ContentProvider (GIRAL-016)`)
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
| [GIRAL-010](#giral-010) | Packaging / Build System | Critical | Resolved (`0.1.0-alpha.3`) | `PrepareBlueprint` emits `*.blp.giral.xml` into `AdditionalFiles`, breaking every project using `Tmds.DBus.Generator` (`DBUS1001` / `DBUS1011`) |
| [GIRAL-011](#giral-011) | API Design | Low | Resolved (`0.1.0-alpha.3`) | No concise `Observe` / callback shorthand for reacting to `INotifyPropertyChanged` properties outside widget-property targets |
| [GIRAL-012](#giral-012) | Bug / Source Generator Regression | Critical | Resolved (`0.1.0-alpha.4`) | `BindingGenerator` `CandidateSymbols` fallback falsely matches wrong `AddToggle<TSource>` / `Observe` overload whenever a callback references a Blueprint-generated widget property (`GIRAL032` / `GIRAL033`) |
| [GIRAL-013](#giral-013) | Bug / Source Generator | Critical | Resolved (`0.1.0-alpha.5`) | Multi-source `.From(...)` chained onto `Bind(BlueprintGeneratedWidget, ...)` silently skipped interception for 3-source `.From` and block-bodied combine lambdas (runtime `NotSupportedException`), and degraded 2-source expression `.From` to `observeWholeRoot: true` |
| [GIRAL-014](#giral-014) | Bug / Threading | Critical | Resolved (`0.1.0-alpha.6`) | Accessing `View<TRoot>.ViewAsync` / `Async` from a background thread (e.g. `ViewAsync.Post(...)`) threw `InvalidOperationException` via lazy `EnsureLifetime()` / `EnsureThread()` |
| [GIRAL-015](#giral-015) | Bug / Shortcuts | High | Resolved (`0.1.0-alpha.7`) | `Shortcuts` hardcoded `PropagationPhase.Bubble`, causing `Left`/`Right`/`Up`/`Down`/`space`/`Return` playback shortcuts to be swallowed by focused widgets and `GtkWindow` `move-focus` |
| [GIRAL-016](#giral-016) | Bug / Collections DnD | High | Resolved (`0.1.0-alpha.8`) | `BindItems(...).AllowReorder(...)` initialized `GObject.Value(row)` with `G_TYPE_OBJECT` instead of `CollectionRow.GetGType()`, causing `Gtk.DropTarget` to reject all reorder drops |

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

---

### GIRAL-010

- **ID:** `GIRAL-010`
- **Category:** Packaging / Build System (Source Generator Ecosystem Interoperability)
- **Priority:** Critical
- **Status:** Resolved in `0.1.0-alpha.3` (verified in standalone repro and SilverScreen in-place upgrade without deleting `obj/`)
- **Affected functionality:** Compiling `SilverScreen.App` (and any Linux GTK4/Libadwaita application that uses `Tmds.DBus.Generator` for MPRIS, Freedesktop Portals, ScreenSaver inhibition, etc.).
- **Expected behavior:**
  Giral's intermediate compiled Blueprint metadata files added to MSBuild `AdditionalFiles` should use a Giral-specific non-`.xml` extension (or otherwise avoid colliding with generic `.xml` conventions used by standard .NET Linux Roslyn generators) so Giral coexists cleanly with `Tmds.DBus.Generator` and other source generators in the same project.
- **Actual behavior:**
  `Giral.Build`'s `PrepareBlueprint` task writes every Blueprint's intermediate metadata file with suffix `.giral.xml` (e.g., `obj/Debug/net11.0/giral/blueprint/Shell/MainWindow.blp.giral.xml`) and `build/Giral.targets` adds all of them to MSBuild `AdditionalFiles`.
  `Tmds.DBus.Generator` (`0.95.3`, the standard AOT-compatible D-Bus source generator on .NET Linux) scans **all `AdditionalFiles` ending in `.xml`** and fails compilation for every single Blueprint file in the project with:
  - `warning DBUS1011`: `DBusInterface` item not used (becomes an error under `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`), and
  - `error DBUS1001`: `The AdditionalFile '...blp.giral.xml' is missing the required 'Namespace' metadata.` (unconditional hard compiler error even without `TreatWarningsAsErrors`).
  In SilverScreen (50 Blueprint files), this produces **100 hard compiler errors** (`50 × DBUS1001` + `50 × DBUS1011`), while SilverScreen's C#, Blueprint, and Giral source generation itself has **0 errors and 0 warnings**.
- **Reproduction:**
  Verified in an independent minimal project with **zero** D-Bus XML files (`Repro.csproj` + a single 5-line `MainWindow.blp`):
  ```xml
  <!-- Repro.csproj -->
  <Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup>
      <OutputType>Exe</OutputType>
      <TargetFramework>net11.0</TargetFramework>
      <Nullable>enable</Nullable>
      <ImplicitUsings>enable</ImplicitUsings>
    </PropertyGroup>
    <ItemGroup>
      <PackageReference Include="Giral" Version="0.1.0-alpha.2" />
      <PackageReference Include="Tmds.DBus.Protocol" Version="0.95.2" />
      <PackageReference Include="Tmds.DBus.Generator" Version="0.95.3" PrivateAssets="all" />
    </ItemGroup>
  </Project>
  ```
  ```blueprint
  /* MainWindow.blp */
  using Gtk 4.0;
  Gtk.ApplicationWindow root { title: "Repro"; }
  ```
  Running `dotnet build Repro.csproj` immediately fails with:
  ```
  CSC : warning DBUS1011: The AdditionalFile '.../obj/Debug/net11.0/giral/blueprint/MainWindow.blp.giral.xml' is not a DBusInterface item...
  CSC : error DBUS1001: The AdditionalFile '.../obj/Debug/net11.0/giral/blueprint/MainWindow.blp.giral.xml' is missing the required 'Namespace' metadata.
  ```
- **Evidence:**
  - `../Giral/src/Giral.Build/PrepareBlueprint.cs:52` emits `relativeSource + ".giral.xml"`
  - `../Giral/build/Giral.targets:165` adds `@(_GiralPreparedMetadata)` to `<AdditionalFiles Include="..." />`
  - `../Giral/src/Giral.Generator/` filters on `.EndsWith(".giral.xml", StringComparison.OrdinalIgnoreCase)` in 6 files:
    - `ViewGenerator.cs:35`
    - `ComponentGeneration.cs:34`
    - `BindingGenerator.cs:68`
    - `LocalizationGenerator.cs:62`
    - `NativeTypesGenerator.cs:32,148`
    - `BlueprintSourceLoader.cs:54,57`
  - Confirmed in `SilverScreen.App`: `dotnet build src/SilverScreen.App/SilverScreen.App.csproj --no-restore -v minimal 2>&1 | grep -E ": error |: warning " | grep -v "DBUS10"` returns **zero lines** (all 50 migrated views, controllers, and Blueprint files compile cleanly).
- **Framework responsibility:**
  D-Bus integration (MPRIS media controls, Freedesktop Desktop Portals, ScreenSaver inhibition, Power/Session status) is ubiquitous in Linux GTK4/Libadwaita desktop applications, and `Tmds.DBus.Generator` is the standard NativeAOT-compatible .NET D-Bus generator. Consumers should not have to isolate D-Bus types into a separate assembly or write fragile MSBuild workarounds just because Giral's private intermediate Blueprint metadata happens to end in `.xml`.
- **Suggested resolution:**
  Change Giral's intermediate prepared Blueprint metadata suffix from `.giral.xml` to a non-`.xml` extension such as `.giral.ui` or `.giralbp` (still containing the exact same XML payload internally) in `PrepareBlueprint.cs:52` and the 6 `Giral.Generator` `.EndsWith(...)` checks listed above.
- **Desired consumer experience:**
  Referencing `Giral` / `Giral.Adwaita` alongside `Tmds.DBus.Generator` in the same desktop application `.csproj` builds cleanly with zero warnings or errors and requires no MSBuild workarounds.
- **Migration impact:** **Blocks** compiling `SilverScreen.App`, running `dotnet test SilverScreen.slnx`, executing runtime verification under Broadway, and publishing/verifying NativeAOT. Migration of all 50 views and services is complete and waiting on a fixed Giral package (no workaround has been added per the escalation policy).

---

### GIRAL-011

- **ID:** `GIRAL-011`
- **Category:** API Design / Ergonomics
- **Priority:** Low
- **Status:** Resolved in `0.1.0-alpha.3` (adopted across all 13 SilverScreen views; exposed `GIRAL-012` on `BindingScope<T>.Observe(other, selector, callback)` when callback touches a generated Blueprint widget)
- **Affected functionality:** Views that receive a DI-injected `INotifyPropertyChanged` ViewModel or service (e.g., `ShellNavigator`, `ChannelViewModel`, `SubscriptionsViewModel`, `QueueViewModel`, `CommentsViewModel`) and run a C# render/update callback when a property changes.
- **Expected behavior:**
  Subscribing a view-lifetime-scoped callback to a property on an `INotifyPropertyChanged` object (without targeting a GTK widget property) should have a concise, discoverable API on `View` / `BindingScope<TSource>` (e.g., `ViewBindings.Observe(navigator, static n => n.CanGoBack, UpdateBackButton)` or `ViewBindings.For(vm).Observe(static v => v.State, Render)`).
- **Actual behavior:**
  Currently, reacting to a property change on a secondary/DI-injected `INotifyPropertyChanged` object via Giral's binding system requires constructing a `BindingEndpoint<T>.WriteOnly(...)` manually:
  ```csharp
  ViewBindings.For(vm)
      .Bind(BindingEndpoint<ChannelState>.WriteOnly(Render))
      .From(static v => v.State);
  ```
  Additionally, `View<TRoot, TViewModel>.ViewModel` is read-only (designed exclusively for `BindItem` / `IViewModelHost`), which caused initial confusion (`CS0200`) when authoring views whose ViewModel comes from constructor DI rather than a parent item template.
- **Evidence:**
  Repeated across `ChannelAboutPopoverView`, `ChannelControlsBarView`, `ChannelProfileCardView`, `SubscriptionsView`, `SubscriptionsChannelBarView`, `QueueView`, `CommentsView`, `NavigationBackButtonView`, and `PreferencesDialog`.
- **Framework responsibility:**
  Reactive UI state observation tied to `ViewBindings` (`LifetimeScope`) / `Bindings` (`ActivationScope`) is a core presentation primitive that Giral's binding engine already supports under the hood via `BindingEndpoint<T>.WriteOnly`. Exposing a one-line `Observe` / `OnChanged` helper removes boilerplate and makes the API significantly more discoverable.
- **Suggested resolution:**
  Add `Observe<TValue>(Expression<Func<TSource, TValue>> property, Action<TValue> onChanged)` on `BindingScope<TSource>` (and `Observe<TSource, TValue>(TSource source, Expression<Func<TSource, TValue>> property, Action<TValue> onChanged)` on `BindingScope`), delegating to `Bind(BindingEndpoint<TValue>.WriteOnly(onChanged)).From(property)`.
- **Desired consumer experience:**
  ```csharp
  ViewBindings.For(vm).Observe(static v => v.State, Render);
  // or:
  ViewBindings.Observe(navigator, static n => n.ShowShellBackButton, v => Root.Visible = v);
  ```
- **Migration impact:** Non-blocking; `BindingEndpoint<T>.WriteOnly(...)` works cleanly today.

---

### GIRAL-012

- **ID:** `GIRAL-012`
- **Category:** Bug / Source Generator Regression (introduced in `0.1.0-alpha.3`)
- **Priority:** Critical
- **Status:** Resolved in `0.1.0-alpha.4` (verified in standalone repro and full SilverScreen solution build + 790/790 unit tests passing)
- **Affected functionality:**
  1. `Actions.AddToggle(string name, bool initialState, Action<bool> execute, ...)` in `MainWindow.cs:167` (and any `[View]` calling callback-based `Actions.AddToggle` whose callback references a Blueprint-generated widget property).
  2. `BindingScope<TViewModel>.Observe(otherSource, selector, onChanged)` in `CommentRowView.cs:110` (and any `View<TRoot, TViewModel>` observing a secondary `INotifyPropertyChanged` source whose `onChanged` callback references a Blueprint-generated widget property).
- **Expected behavior:**
  1. Calling the non-intercepted callback overload `Actions.AddToggle("toggle-queue", initialState: false, active => { QueueSplitView.ShowSidebar = active; }, shortcut: ..., metadata: ...)` inside a `[View]` should not be intercepted as `AddToggle<TSource>(string, TSource, Func<TSource, bool>, ...)` and should compile cleanly.
  2. Calling `Bindings.Observe(secondarySource, static ctx => ctx.Prop, value => GeneratedWidget.Prop = value)` inside a `View<TRoot, TViewModel>` should resolve to the 4-parameter explicit-source `BindingScope<T>.Observe<TOther, TValue>(TOther, Func<TOther, TValue>, Action<TValue>, bool = true)` overload rather than the 3-parameter implicit-source `Observe<TValue>(Func<TSource, TValue>, Action<TValue>, bool = true)` overload.
- **Actual behavior:**
  In `0.1.0-alpha.3`, `BindingGenerator.Transform` (`../Giral/src/Giral.Generator/BindingGenerator.cs:132-155`) widened its `symbolInfo.CandidateSymbols` fallback from `candidate.Parameters.Length != argCount` to `argCount < minArgs || argCount > candidate.Parameters.Length` to support optional parameters (such as `Observe(..., invokeImmediately = true)`).
  Because `ViewGenerator` and `BindingGenerator` execute in the same Roslyn generator pass, any invocation whose callback lambda references a Blueprint-generated widget property (e.g. `QueueSplitView`, `CommentReplyAvatar`, `SplitView`) has `symbolInfo.Symbol == null` and lists all overloads in `symbolInfo.CandidateSymbols`. The fallback loop then:
  1. **For `Actions.AddToggle(...)`:** skips the actual target overload `AddToggle(string, bool, Action<bool>, ...)` (since `ClassifyMethod` returns `InvocationKind.None` for it), then blindly matches `AddToggle<TSource>(string, TSource, Func<TSource, bool>, ...)` purely because `argCount` is in `[3, 6]` — ignoring named arguments (`initialState:`, `metadata:` which don't exist on `AddToggle<TSource>`), parameter types (`bool` vs `where TSource : class`), and lambda kind (`Action<bool>` vs `Func<TSource, bool>`). This produces hard error **`GIRAL032`** (for block lambdas) or **`GIRAL033`** (for expression lambdas).
  2. **For `BindingScope<TViewModel>.Observe(secondary, selector, callback)`:** sees `argCount == 3`, encounters the 3-parameter implicit-source `Observe(Func<TViewModel, TValue>, Action<TValue>, bool = true)` (`minArgs = 2, maxArgs = 3`) BEFORE the 4-parameter explicit-source `Observe(TOther, Func<TOther, TValue>, Action<TValue>, bool = true)` (`minArgs = 3, maxArgs = 4`), treats `arg[0]` (`secondary`) as the selector lambda, and emits false **`GIRAL032: Observe selector must be an inline lambda expression`**.
- **Reproduction:**
  Verified in an independent 50-line standalone project (`Repro.csproj` referencing `Giral 0.1.0-alpha.3` + `Giral.Adwaita 0.1.0-alpha.3` + a 7-line `MainWindow.blp` defining `Adw.OverlaySplitView split_view`):
  ```csharp
  [View]
  public sealed partial class MainWindow(PrimaryVm vm, SecondaryService secondary)
      : Window<Adw.ApplicationWindow, PrimaryVm>(vm)
  {
      protected override void BindActions()
      {
          // Case 1: fails with GIRAL033
          Actions.AddToggle("toggle-sidebar", false, active => SplitView.ShowSidebar = active);

          // Case 1b: fails with GIRAL032 (even with named args initialState:/metadata:)
          Actions.AddToggle(
              "toggle-sidebar-named",
              initialState: false,
              active => { SplitView.ShowSidebar = active; },
              shortcut: "<Control><Shift>q",
              metadata: new CommandMetadata { Id = "win.toggle", Title = "Toggle" });
      }

      protected override void OnViewModelBound()
      {
          // Case 2: fails with GIRAL032 despite passing an inline lambda selector
          Bindings.Observe(secondary, static s => s.Status, status =>
          {
              SplitView.ShowSidebar = status.Length > 0;
          });
      }
  }
  ```
- **Evidence:**
  - Standalone `dotnet build` output (`0.1.0-alpha.3`):
    ```
    MainWindow.cs(26,9): error GIRAL033: Computed or multi-value source expressions are read-only and cannot be used with TwoWay or OneWayToSource.
    MainWindow.cs(29,9): error GIRAL032: Toggle property selector must be an inline lambda expression (for example model => model.Enabled) so two-way updates and notifications work without reflection.
    MainWindow.cs(45,9): error GIRAL032: Observe selector must be an inline lambda expression (such as vm => vm.State).
    ```
  - SilverScreen `dotnet build` output (`0.1.0-alpha.3`):
    ```
    CommentRowView.cs(110,9): error GIRAL032: Observe selector must be an inline lambda expression (such as vm => vm.State).
    MainWindow.cs(167,9): error GIRAL032: Toggle property selector must be an inline lambda expression (for example model => model.Enabled) so two-way updates and notifications work without reflection.
    ```
  - Source location: `../Giral/src/Giral.Generator/BindingGenerator.cs:132-155` (`CandidateSymbols` fallback loop introduced in commit `2ae7a25f`).
- **Framework responsibility:**
  Referencing Blueprint-generated widget properties inside `Actions.AddToggle` callbacks and `Bindings.Observe` callbacks is core, everyday Giral `[View]` usage. `BindingGenerator`'s overload disambiguation when `symbolInfo.Symbol` is null due to sibling-generator symbols must accurately match parameter names, argument kinds (lambda vs non-lambda selector position), and non-intercepted overloads.
- **Suggested resolution:**
  In `BindingGenerator.cs:132-155`, when resolving `symbolInfo.CandidateSymbols`:
  1. Reject any candidate where a named argument in `invocation.ArgumentList.Arguments` does not match a parameter name on `candidate` (immediately eliminates `AddToggle<TSource>` when `initialState:` or `metadata:` is passed).
  2. For `ActionToggleSource` (`AddToggle<TSource>`): verify `arg[1]` is NOT a `bool` / value type (`TSource : class`) and that a non-intercepted `AddToggle(string, bool, Action<bool>, ...)` or `AddToggle(string, BindingEndpoint<bool>, ...)` overload isn't the actual match (e.g., if `arg[1]` has type `bool` or `BindingEndpoint<bool>`, bail out and return `null` instead of intercepting).
  3. For `ObserveSource` on `BindingScope<TSource>`: check argument shapes when disambiguating the 3-parameter implicit-source vs 4-parameter explicit-source overload — specifically, if `arg[0]` is NOT a lambda and `arg[1]` IS a lambda (or `arg[2]` is a lambda rather than a `bool`), select the 4-parameter explicit-source overload! Similarly, if `arg[0]` has type `BindingEndpoint<T>`, bail out to the non-intercepted `Observe(BindingEndpoint<T>, Action<T>, bool = true)` overload.
- **Desired consumer experience:**
  Both `Actions.AddToggle("toggle-queue", initialState: false, active => { QueueSplitView.ShowSidebar = active; }, ...)` and `Bindings.Observe(rowContext, static ctx => ctx.ComposerAvatarTexture, texture => { CommentReplyAvatar.CustomImage = texture!; })` compile cleanly with zero diagnostics.
- **Migration impact:** **Blocks** compiling `SilverScreen.App` (only these 2 errors remain across all 50 views and 0 warnings), running `dotnet test SilverScreen.slnx`, Broadway runtime verification, and NativeAOT publish/verification. No workaround has been added per the escalation policy.

---

### GIRAL-013

- **ID:** `GIRAL-013`
- **Category:** Bug / Source Generator (Silent Runtime Failure)
- **Priority:** Critical
- **Status:** Resolved in `0.1.0-alpha.5` (`e66b7c0`, verified in `Giral.Gallery` `hosting-smoke.sh`, standalone `repro-giral-013`, SilverScreen Broadway runtime harness, and Linux x64 NativeAOT publish + `--smoke`)
- **Affected functionality:** Runtime startup of `SilverScreen.App` (`AccountHeaderButtonView.cs:25-60` — multi-source bindings targeting Blueprint-generated widgets `AccountStatusStack` and `AccountAvatar`).
- **Expected behavior:**
  Multi-source `.From(...)` bindings chained onto `Bind(BlueprintGeneratedWidget, ...)` should behave identically to bindings targeting non-generated widgets like `Root`:
  1. 2-source `.From(s1, s2, (a, b) => { ... })` with a block-bodied combine lambda should be intercepted at compile time.
  2. 3-source `.From(s1, s2, s3, (a, b, c) => ...)` (and explicit-source 2/3-source overloads) should be intercepted at compile time.
  3. Simple property selectors (`vm => vm.HasManualSession`, `vm => vm.ProfileStatus`) in multi-source `.From(...)` targeting a Blueprint-generated widget should generate targeted `CreatePropertyEndpoint` subscriptions rather than degrading to `observeWholeRoot: true`.
- **Actual behavior:**
  When `Bind(BlueprintGeneratedWidget, w => w.Prop)` is chained with multi-source `.From(...)`, the call enters `BindingGenerator.TryTransformUnresolvedChainCall` (because `BlueprintGeneratedWidget` comes from sibling `ViewGenerator`), where three defects occur with **zero compiler warnings or errors**:
  1. **Block-bodied combine lambda silently un-intercepted (`BindingGenerator.cs:1182`):** `TryBindCombineSpeculatively` rejects `BlockSyntax` (`paren.Body is not ExpressionSyntax body`), returning `false` and leaving `.From(...)` un-intercepted — causing an unhandled runtime `NotSupportedException: Multi-value source selector for '...' was not intercepted at compile time` when the view initializes (`AccountHeaderButtonView.cs:26`).
  2. **3-source `.From(s1, s2, s3, combine)` silently un-intercepted (`BindingGenerator.cs:510-523`):** `TryTransformUnresolvedChainCall` only handles `args.Count == 3` (2-source implicit) and completely omits `args.Count == 4` (3-source implicit, e.g. `AccountHeaderButtonView.cs:54`) as well as explicit-source multi-value overloads (`TargetBinding<TTarget>.From(source, s1, s2, ...)` / `From(source, s1, s2, s3, ...)`). Compiles with 0 diagnostics, crashes at runtime with `NotSupportedException`.
  3. **2-source expression `.From(s1, s2, (a, b) => expr)` degrades to `observeWholeRoot: true` (`BindingGenerator.cs:2122`):** `BuildMultiSourceSite` calls `AnalyzeLambdaSource(paramSymbol!, lambdaBody!, ...)` against the original `SemanticModel` (where `paramSymbol` is an `ErrorType` on unresolved chains) instead of the speculative semantic model, generating `CreateComputedEndpoint(..., new PathChain[] { }, observeWholeRoot: true)` even for simple property selectors (`AccountHeaderButtonView.cs:59`, `Giral.Bindings.g.cs:166`).
- **Reproduction:**
  Verified in an independent 45-line standalone project (`Repro.csproj` referencing `Giral 0.1.0-alpha.4` + `Giral.Adwaita 0.1.0-alpha.4`, `MainWindow.blp` with `Gtk.Label block_label`, `three_source_label`, `two_source_expr_label`):
  ```csharp
  [View]
  public sealed partial class MainWindow(SampleVm vm) : Window<Adw.ApplicationWindow, SampleVm>(vm)
  {
      protected override void OnViewModelBound()
      {
          // Case 1: 2-source .From with block-bodied combine lambda -> silently un-intercepted, crashes at runtime!
          Bind(BlockLabel, l => l.Label_)
              .From(v => v.Active, v => v.Status, static (a, s) =>
              {
                  var label = a ? $"on:{s}" : "off";
                  return label;
              });

          // Case 2: 3-source .From -> silently un-intercepted, crashes at runtime!
          Bind(ThreeSourceLabel, l => l.Label_)
              .From(v => v.Active, v => v.Status, v => v.Name,
                  static (a, s, n) => a ? $"{n} ({s})" : string.Empty);

          // Case 3: 2-source expression .From -> intercepted, but degrades to observeWholeRoot: true!
          Bind(TwoSourceExprLabel, l => l.Label_)
              .From(v => v.Active, v => v.Status, static (a, s) => a ? s.ToString() : "off");
      }
  }
  ```
- **Evidence:**
  - Standalone `dotnet build` succeeds with 0 errors, then fails immediately on launch under Broadway:
    ```
    ERROR [Host/Execution:CommandLine] System.NotSupportedException: Multi-value source selector for 'SampleVm' was not intercepted at compile time. Pass inline lambda expressions with Giral.Generator enabled, or use BindingEndpoint<T>.Combine.
       at Giral.TargetBinding`2.From[T1,T2,TSourceValue](Func`2 first, Func`2 second, Func`3 combine)
       at Repro.MainWindow.OnViewModelBound() in .../repro-giral-013/MainWindow.cs:line 22
    ```
  - SilverScreen `--smoke` under Broadway fails identically at `AccountHeaderButtonView.cs:line 25`, and `SilverScreen.App`'s generated `Giral.Bindings.g.cs:152-170` confirms:
    - `Bind(Root, ...).From(3 args)` → properly intercepted (`Intercept_41`) with `CreatePropertyEndpoint` for all 3 properties.
    - `Bind(AccountStatusStack, ...).From(2 args, block body)` → missing from `Giral.Bindings.g.cs`.
    - `Bind(AccountAvatar, a => a.Text).From(3 args)` → missing from `Giral.Bindings.g.cs`.
    - `Bind(AccountAvatar, a => a.ShowInitials).From(2 args, expr)` → generated `Intercept_44` with `observeWholeRoot: true`.
  - Source locations in `../Giral/src/Giral.Generator/BindingGenerator.cs`:
    - Lines `510-523`: `TryTransformUnresolvedChainCall` missing `args.Count == 4` (3-source implicit) and explicit-source multi-value overloads.
    - Lines `1171-1202`: `TryBindCombineSpeculatively` rejects `BlockSyntax` combine lambdas (`paren.Body is not ExpressionSyntax`).
    - Lines `2102-2122`: `BuildMultiSourceSite` analyzes selectors against the non-speculative `SemanticModel` instead of speculative binding when `paramSymbol.Type` is unresolved.
- **Framework responsibility:**
  Multi-source `.From(...)` is a flagship declarative binding API in Giral and works when targeting `Root`, so failing silently at compile time and crashing at runtime solely because the target widget was declared in Blueprint is a serious correctness trap for ordinary consumers.
- **Suggested resolution:**
  1. In `TryTransformUnresolvedChainCall` (`BindingGenerator.cs:510-523`), add support for `args.Count == 4` (3-source implicit `TargetBinding<TSource, TTarget>.From(s1, s2, s3, combine)`) as well as explicit-source multi-value overloads (`args.Count == 4` / `args.Count == 5` when `args[0]` is a non-lambda source object).
  2. In `TryBindCombineSpeculatively` (`BindingGenerator.cs:1171-1202`), support both expression-bodied AND block-bodied `ParenthesizedLambdaExpressionSyntax` (e.g., parse `var _giral_spec = ({paramList}) => {paren.Body.ToFullString()};` and read `((IMethodSymbol)specModel.GetSymbolInfo(specLambda).Symbol).ReturnType`, falling back to `return` statement expression types if needed).
  3. In `BuildMultiSourceSite` (`BindingGenerator.cs:2102-2122`), fall back to `TryBindLambdaSpeculatively` when `paramSymbol` is an error type / unresolved (matching `BuildSingleSourceSite`), so selectors targeting Blueprint-generated widgets emit exact `CreatePropertyEndpoint` / `PathChain` subscriptions rather than `observeWholeRoot: true`.
- **Desired consumer experience:**
  Multi-source `.From(...)` (2 or 3 selectors, expression or block combine lambda) works identically whether targeting `Root` or any Blueprint-generated widget property, with targeted property subscriptions and zero runtime `NotSupportedException`.
- **Migration impact:** **Blocks** running `SilverScreen.App` at runtime (`--smoke` Broadway verification, interactive runtime verification, and NativeAOT runtime verification). Compilation and all 790 unit tests already pass on `0.1.0-alpha.4`; no workaround has been added per the escalation policy.

---

### GIRAL-014

- **ID:** `GIRAL-014`
- **Category:** Bug / Threading
- **Priority:** Critical
- **Status:** Resolved in `0.1.0-alpha.6` (`1a3e190`, verified in `Giral.Gallery` `hosting-smoke.sh` and SilverScreen runtime)
- **Affected functionality:** Home feed (`VideoListView.OnStateChanged`), `LibraryView`, `NowPlayingHeaderBarView`, and any Giral `View<TRoot>` calling `ViewAsync.Post(...)` / `Async.Post(...)` from a background thread (such as a `ConfigureAwait(false)` service callback or background event).
- **Expected behavior:**
  Once a `View<TRoot>` has its `ViewContext` attached on the UI thread, `ViewAsync.Post(...)` and `Async.Post(...)` should be safely callable from any background thread (even if `ViewAsync` / `Async` were never previously accessed on the UI thread, and even after view retirement where late posts should cleanly no-op).
- **Actual behavior:**
  `View<TRoot>.ViewAsync` (`../Giral/src/Giral/Views/View.cs:52`) lazily constructed `viewAsyncScope` by calling `Lifetime` → `EnsureLifetime()` → `EnsureThread()`, which threw `System.InvalidOperationException: A view must be initialized and released on its creation thread.` on the first background-thread `ViewAsync.Post(...)` call. `ReleaseOwnedResources()` also cleared `viewAsyncScope = null`, causing late background posts after retirement to throw the same error.
- **Evidence:**
  Live SilverScreen run stack trace when `PagedFeedEngine.ExecuteFetchAsync` published feed results from a worker thread:
  ```
  System.InvalidOperationException: A view must be initialized and released on its creation thread.
     at Giral.View`1.EnsureThread()
     at Giral.View`1.EnsureLifetime()
     at Giral.View`1.get_Lifetime()
     at Giral.View`1.get_ViewAsync()
     at SilverScreen.Browsing.Components.VideoListView.OnStateChanged(...)
  ```
- **Resolution (`1a3e190` in `0.1.0-alpha.6`):**
  Made `viewAsyncScope`, `asyncScope`, and `activationAsyncScope` `volatile`, eagerly initialized `viewAsyncScope` and `asyncScope` on the UI thread in `AttachContext` (and updated `asyncScope` on binding-lifetime replacement and `activationAsyncScope` on `Activate`), retained the retired `AsyncScope` references after `ReleaseOwnedResources()` so late background-thread posts drop cleanly via `!Lifetime.IsActive`, and guarded `AsyncScope.Post` against `UiDispatcher` stopping races during shutdown.

---

### GIRAL-015

- **ID:** `GIRAL-015`
- **Category:** Bug / Missing Capability (Shortcuts & GTK4 Event Propagation)
- **Priority:** High
- **Status:** Resolved in `0.1.0-alpha.7` (`05d9cba`, verified in `Giral.Gallery` `hosting-smoke.sh` and SilverScreen runtime)
- **Affected functionality:** Playback keyboard shortcuts (`Left`, `Right`, `Up`, `Down`, `space`, `Return`) in `EmbeddedPlayerView`, as well as any Giral view using `ShortcutOptions.Playback`, `ShortcutOptions.ActivePlayback`, `Shortcuts.SetPlayback`, or `[Action(..., AllowBareKeys = true)]` for navigation/activation keys.
- **Expected behavior:**
  Playback and canvas views should be able to intercept keys such as `Left`, `Right`, `Up`, `Down`, `space`, and `Return` in `Gtk.PropagationPhase.Capture` before child widgets (`Gtk.Button`, `Gtk.Scale`) or `Gtk.Window`'s built-in `move-focus` bindings consume them, while still respecting focused text inputs (`Gtk.Editable`, `Gtk.TextView`), open `Gtk.Popover`s, open `Adw.Dialog` overlays, and view mapped/visibility state.
- **Actual behavior:**
  `Shortcuts.GetOrCreateController` (`../Giral/src/Giral/Actions/Shortcuts.cs:651`) unconditionally hardcoded `PropagationPhase.Bubble`. In GTK4, `ShortcutScope.Managed` controllers run via `GtkWindow`'s `GtkShortcutManager` in Bubble phase *after* focused child widgets (`Gtk.Button` consumes `space`/`Return`; `Gtk.Scale` consumes arrow keys) and *after* `GtkWindow`'s own `move-focus` class bindings (`Left`/`Right`/`Up`/`Down`). As a result, plain letter keys (`l`, `d`, `j`, `k`, `f`, `m`) worked while `Left`, `Right`, `Up`, `Down`, `space`, and `Return` were silently swallowed.
- **Resolution (`05d9cba` in `0.1.0-alpha.7`):**
  Added `PropagationPhase` to `ShortcutOptions`, `CommandMetadata`, `CommandDefinition`, `[Action]`, `[Shortcut]`, and `ActionGeneration.cs`, and defaulted `ShortcutOptions.Playback`, `ShortcutOptions.ActivePlayback`, and `Shortcuts.SetPlayback` to `Gtk.PropagationPhase.Capture`. For `Local + Capture`, Giral attaches a `Capture`-phase `Gtk.ShortcutController` directly on the widget. For `Managed + Capture` (since GTK4 ignores `Capture` on `ShortcutScope.Managed` controllers), Giral attaches a `Local + Capture` controller to the widget's `Gtk.Root` (tracked via `notify::root` and cleaned up on dispose) and guards activation against unmapped views, focused text inputs, and foreign `Gtk.Popover` / `Adw.Dialog` overlays.

---

### GIRAL-016

- **ID:** `GIRAL-016`
- **Category:** Bug / Collections Drag-and-Drop
- **Priority:** High
- **Status:** Resolved in `0.1.0-alpha.8` (`f29abc6`, verified in `Giral.Gallery` `hosting-smoke.sh` and SilverScreen build/tests)
- **Affected functionality:** Drag-and-drop reordering in `QueueView` (`BindItems(QueueList).AllowReorder(...)`) and any Giral collection using `AllowReorder`.
- **Expected behavior:**
  Dragging a reorderable row over another row should show drop-before / drop-after feedback and reorder the items on release.
- **Actual behavior:**
  Holding and dragging a row started the drag and moved the drag preview with the pointer, but hovering and releasing over another row never triggered `DropTarget.OnEnter`, `OnMotion`, or `OnDrop`, so the items never switched places.
- **Root cause:**
  In `../Giral/src/Giral/Collections/ItemsBinding.cs:753`, `dragSource.OnPrepare` created `new GObject.Value(row)`. In Gir.Core, the `Value(GObject.Object)` constructor initializes the `GValue` with `GObject.Type.Object` (`GObject`) rather than the object's concrete `GType` (`GiralCollectionRow`). Meanwhile, `Gtk.DropTarget.New(CollectionRow.GetGType(), Gdk.DragAction.Move)` only accepts `GiralCollectionRow`. Because `GObject` is not a subtype of `GiralCollectionRow`, `Gdk.ContentFormats.Match` returned `false` and GTK4 rejected every drop target.
- **Resolution (`f29abc6` in `0.1.0-alpha.8`):**
  Initialized the `GValue` with `new GObject.Value(CollectionRow.GetGType())` followed by `val.SetObject(row)` before calling `Gdk.ContentProvider.NewForValue(val)`, and added an end-to-end `DragSource.prepare` → `ContentFormats.Match` → `DropTarget.drop` regression check in `samples/Giral.Gallery/CollectionChecks.cs`.

---

### GIRAL-017

- **ID:** `GIRAL-017`
- **Category:** Bug / Actions & GTK4 Action Muxer
- **Priority:** High
- **Status:** Resolved in `0.1.0-alpha.9` (`df58f64`, verified in `Giral.Gallery` `hosting-smoke.sh` and SilverScreen Broadway probe)
- **Affected functionality:** All context menu and overflow `MenuButton` options in `LibraryItemCardView` (and any Giral `View` or recycled collection item template that creates a `Gtk.MenuButton` or `Gtk.PopoverMenu` during Blueprint loading / `OnInitialized` and registers actions via `ItemActions(...)` in `OnViewModelBound()` or later in `OnActivated()`).
- **Expected behavior:**
  Actions registered via `ItemActions(prefix)` (or `ActionScope.ForWidget(Root, ...)`) after the view/item root widget is attached to a `Gtk.Window` should be resolved and enabled in descendant `Gtk.MenuButton` popovers and `Gtk.PopoverMenu` instances.
- **Actual behavior:**
  Every menu option in `LibraryItemCardView`'s overflow `MenuButton` and right-click `PopoverMenu` appeared disabled (`sensitive=False`, `popover.ActivateAction("libcard.play", null) == false`), even though `Root.ActivateAction("libcard.play", null)`, `Card.ActivateAction(...)`, and `MenuButton.ActivateAction(...)` all returned `true`.
- **Root cause:**
  In GTK4, widgets lazily allocate their `GtkActionMuxer` on the first `gtk_widget_insert_action_group` call. When a view or item template root is attached to a `Gtk.Window` before any action group is inserted on it, already-created descendant `Gtk.PopoverMenu`s (including `Gtk.MenuButton`'s internal popover) parent their `GtkActionMuxer` directly to the ancestor `Gtk.Window` muxer. When `ItemActions(prefix)` later calls `Root.InsertActionGroup(prefix, group)` during `OnViewModelBound()` (after `slot.SetChild(widget)` has rooted the widget), GTK4 creates a new `GtkActionMuxer` on `Root` but fails to reparent existing descendant `Gtk.Popover` muxers onto it.
- **Resolution (`df58f64` in `0.1.0-alpha.9`):**
  Pre-initialized the `GtkActionMuxer` on non-window `View<TRoot>` roots in `View.InitializeBlueprint()` (and on non-`View` item template roots in `TemplateFactorySupport.Setup` and `ItemsSurface.CreateEntry`) via `widget.InsertActionGroup("__giral_muxer", null)` before the widget is attached to a window. Subsequent `InsertActionGroup` / removal / recycling cycles update the existing muxer and propagate cleanly to all descendant `Gtk.PopoverMenu` and `Gtk.MenuButton` instances. Added a regression check for nested `MenuButton` popovers (initial bind + recycled bind) in `samples/Giral.Gallery/ActionChecks.cs`.
