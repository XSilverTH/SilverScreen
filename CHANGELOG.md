# Changelog

All notable changes to SilverScreen are documented in this file.

## [0.7.0] - 2026-12-31

### Livestreams

- **Live playback:** Proper support for YouTube livestreams and premieres, including rewinding, live viewer counts, and
  returning to the live broadcast.
- **Live chat:** View chat as an overlay or in a side panel (`C`), send messages when signed in, and replay chat in sync
  on past livestreams.
- **Upcoming & premieres:** Scheduled streams and premieres open a waiting room with a countdown, a notification toggle,
  and an auto-play option.
- **Recording:** Record active livestreams to the Library from the current time or the start of the broadcast, with an
  option to save chat for offline replay.

### Offline Mode & Downloads

- **Offline Mode:** SilverScreen now opens in Offline Mode automatically when YouTube is unreachable, hiding
  network-dependent features. You can also switch to it manually from the account menu and go back online once
  connectivity returns.
- **Multiple offline tracks:** You can now keep multiple video qualities, audio tracks, and subtitles downloaded for the
  same video and switch between them offline (while still being able to switch to online-only tracks when connected).
- **Updated download dialog & management:** Choose specific qualities, audio tracks, and subtitles directly when
  downloading, and add or remove individual tracks later from **Manage Offline**.
- **Local watch progress:** Playback position for offline videos is now saved locally so they resume where you left off.

### Player, Audio & Subtitles

- **Audio tracks:** Support for YouTube's multiple audio tracks in the player, with an indicator for auto-dubbed tracks
  and a preferred audio language setting in Preferences.
- **Subtitles:** Subtitles now preserve YouTube's formatting, colors, and positioning (by converting them to `.ass`),
  and slide above the controls bar when it is visible.
- **Loading indicator:** Replaced the separate buffering badge and stream delay bar with a unified centered spinner and
  circular progress ring.

## [0.6.0] - 2026-12-28

### New Features

- **Expanded channel pages:** Added a banner, an About dialog, and dedicated tabs to browse more of a channel inside
  SilverScreen:
    - **Live:** Browse live broadcasts and replays.
    - **Playlists:** Open a playlist to pick videos without leaving the app, or right-click it to play all, shuffle, add
      all to Watch Queue, download the playlist, or copy its link.
    - **Posts:** Read a channel's community posts, view attached images, and browse post comments.
    - **Featured channels:** Browse channels featured by the creator.
- **Multi-channel uploads:** Videos uploaded by more than one creator now show a picker to choose which channel to open.
- **Inline GIFs in comments:** YouTube GIF attachments now play inline in comments and replies.
- **Pause watch history:** Added a toggle to pause watch history for the current session.
- **View counts on video cards:** Video cards now display view counts.

### Player

- **Richer timeline:** Added video chapters, a "most replayed" graph, and a buffer bar.
- **Floating mini-player:** Replaced the header bar now-playing buttons with a floating mini-player pill at the bottom
  of the window.
- **Updated overlay:** Moved on-screen notices to a top-center overlay with an inline volume bar, directional seek
  animations, a notice when SponsorBlock skips a segment, and a restart button when a video ends.
- **More controls:** Added right-click to play/pause, double-click for fullscreen, scroll-wheel volume, `1`–`9` to jump
  to a percentage of the video, and an auto-hiding cursor.
- **Watch Queue separation:** Playing a standalone video no longer affects your Watch Queue, and the queue indicator
  hides when empty.
- **Offline quality indicator:** Downloaded qualities now show a download icon in the quality selector instead of online
  tags.

### Comments

- **Reworked reply threads:** Improved nested replies with compact thread lines, pagination, and animations.
- **Preserved sidebar state:** Closing and reopening the comments sidebar now keeps your scroll position and loaded
  comments.

### Downloads & Interface

- **Download queue popover:** Moved the download queue into a popover in the header bar.
- **Instant feedback:** Liking, disliking, and subscribing now update immediately with notifications.
- **Consistent loading states:** Unified loading indicators across the app and stopped entire lists from flashing when
  refreshing.

### Performance & Memory

- **Faster startup and browsing:** The app launches faster, loads feeds and search results more quickly, and keeps
  loading as you scroll so pages stay filled.
- **Smoother playback:** Reduced stutters when opening the player, opening comments, or leaving a video.
- **Lower memory usage:** Reduced memory use while browsing, viewing long comment threads, scrolling the Library, and
  when the player is idle.

### Fixes

- Bundled Deno in the AppImage so playback and downloads work without installing a separate JavaScript runtime.
- Fixed playback and download errors (HTTP 403) on systems without a standalone JavaScript runtime.
- Fixed channel names on video cards and in the player sometimes opening the wrong channel.
- Fixed newest-first comment sorting.
- Fixed search suggestions.
- Fixed keyboard shortcuts and focus loss interrupting you while typing comments.
- Fixed missing details and premature live badges when opening a video by direct link.
- Fixed a Discord Rich Presence crash on videos with long thumbnail URLs.
- Fixed light mode colors in parts of the interface.
- Fixed the screen staying awake after closing the window.
- Fixed playback controls showing on top of the error screen.
- Fixed player edge buttons getting stuck open when the pointer leaves the window.
- Fixed player edge buttons clipping during slide animations.
- Fixed comments overflowing narrow sidebars.
- Fixed clipped text on skip buttons.

## [0.5.0] - 2026-12-17

- **Giral UI migration:** Rebuilt the app's UI, navigation, preferences, keybinds, dialogs, and list virtualization on
  Giral.
- **Native playback & downloads (`yt-dlp` removed):** Replaced `yt-dlp` with native `YoutubeAPI` stream extraction and
  downloading, removing the `yt-dlp` dependency.
- **Redesigned video info pane:** Updated the description panel with a Libadwaita layout, structured metadata, and
  shortened social link chips.
- **Privacy, ratings & comments:** Made Return YouTube Dislike lookups opt-in (used only for dislikes), fetched video
  likes directly via `YoutubeAPI`, and added comment replies.
- **Playback fixes:** Fixed live replay seeking, desktop idle-lock inhibition, subtitle state persistence,
  expired-stream recovery, 0.25x speed slider snapping, 100% volume clamping, and telemetry throttling.

## [0.4.0] - 2026-11-27

### Offline Library & Downloads

- **Built-in downloader & Library tab:** Added a **Library** tab powered by a `yt-dlp` worker pool with configurable
  concurrency, live progress/speed/ETA tracking, pause and resume across restarts, retry, and cancel cleanup.
- **Presets & download options:** Added a download options dialog (quality, codec, container, audio-only,
  embedded/sidecar subtitles, metadata and thumbnail embedding, and SponsorBlock modes), named presets, and a
  **Downloads** page in Preferences. Downloads can be started from video card menus, the player header, or Watch Queue
  (**Download all**) into either the managed Library (`~/Videos/SilverScreen` by default) or any custom folder.
- **Local-first playback & offline indicators:** Automatically plays downloaded Library copies in both the embedded
  player and external `mpv` (indicating online-only qualities in the selector and notifying on quality mismatches),
  stores SponsorBlock segments locally for offline skipping, continues loading online comments and ratings when
  connected, and displays an offline badge on downloaded videos in feeds.

### Comments

- **Threaded replies & card redesign:** Added hierarchical comment trees with thread lines and on-demand reply loading,
  alongside redesigned comment cards with header like controls and a unified footer reply bar.
- **Commenting & engagement:** Added a comment composer to the sidebar and support for posting, replying, editing,
  deleting, and liking comments.
- **Translation & readability:** Added on-demand comment translation with automatic language detection, a configurable
  YouTube language (`hl`) preference, and expand/collapse toggles for long comments (fixing a text clipping crash and
  empty short comments).

### Channels & Player

- **Channel subscriptions:** Added subscribe and unsubscribe support on channel pages, backed by updated channel ID
  extraction in `YoutubeAPI`.
- **Player & seeking fixes:**
    - Enabled `gtk-primary-button-warps-slider` so clicking the timeline seeks directly on KDE Plasma.
    - Scoped hit-testing on the description cue so it no longer blocks clicks on the progress bar and playhead.
    - Hid center transport controls while loading so they no longer overlap the spinner.
    - Focused the embedded player when re-selecting an already-playing video.

### Visual Polish & Platform

- **Bundled symbolic icons:** Bundled app symbolic icons—including a monochrome `subscriptions-symbolic` icon to prevent
  theme fallbacks to colored emojis—and minified SVG assets.
- **Runtime async:** Enabled .NET 11 `runtime-async` across `SilverScreen.App`, `SilverScreen.Core`, and
  `SilverScreen.Infrastructure`.

## [0.3.0] - 2026-11-26

### Performance & Startup

- **Faster cold launches:** Persisted InnerTube bootstrap metadata and session-keyed account profile metadata to disk so
  the app displays the user profile and begins loading feeds immediately without waiting on homepage HTML scrapes or
  profile network requests.
- **Deferred initialization:** Eliminated cold-start blocking by deferring heavy views and services and optimizing CSS
  loading.
- **UI & networking efficiency:** Reduced UI-thread churn, timer overhead, and list virtualization costs across
  browsing, player, and queue views; wired `Video.PlaybackTracking` with watch HTML fallback; optimized mpv IPC,
  caching, and NativeAOT paths; and updated `YoutubeAPI` with session caching, HTTP/2 connection pooling, and parser
  optimizations.

### Player

- **Stream delay countdown:** Added a native Cairo/Pango countdown progress bar under the loading spinner when
  `ytdl_hook` encounters YouTube stream delays, featuring luminance-aware text contrast and smooth crossfades.
- **Authenticated playback & queue sync:** Restored playback session initialization, authentication cookie leases, and
  cookie forwarding (`--ytdl-raw-options` and libmpv `cookies`/`cookies-file`) for both embedded and external MPV
  playback, along with live queue mutation synchronization.
- **Fixes:** Resolved subtitle selection stubs, info panel toggle behavior, seek event handling, CSS styling fidelity,
  and UTC midnight parsing for `upload_date` across non-UTC locales.
- **Architecture:** Decomposed `EmbeddedPlayerView` into 13 modular child Blueprint views and organized player
  components by feature.

### Browsing & Shell

- **Modular UI architecture:** Decomposed `ChannelView`, `SubscriptionsView`, `VideoCardView`, `AccountPopoverView`, and
  `MainWindow` into smaller child widgets using `ViewBase`/`BindingScope` and `INavigationService`/
  `INotificationService`.
- **Stability:** Fixed avatar pixbuf use-after-free and cancellation races in `SubscriptionsChannelPillView` and
  `ChannelProfileCardView`.

### Privacy & Logging

- **Log anonymization:** Stripped video IDs, titles, watch/media URLs, search queries, channel titles, and `yt-dlp`
  target URLs from application logs.
- **XDG compliance:** Respected `XDG_STATE_HOME` for log file placement.

### Platform, Dependencies & CI

- **Runtime & tooling:** Upgraded to .NET 11 and C# 15, updated project dependencies, and expanded unit test coverage
  across navigation, preferences, player engines, formatting, telemetry, and persistent caching.
- **Release CI:** Updated the Arch Linux release workflow to install the .NET 11 SDK via `dotnet-install.sh` until
  packaged in official repositories.

## [0.2.0] - 2026-11-20

- **Player:** Enabled zero-copy hardware decoding via native Wayland/X11 display handles for libmpv, fixed GLArea
  fractional scaling calculations using native framebuffer dimensions, and added direct scanout support via
  `GtkGraphicsOffload` with overlay widget occlusion handling.
- **App:** Reduced memory usage across feeds, thumbnails, and playback, and added GC native memory pressure tracking
  with widget recycling.
- **Packaging:** Updated AppStream metainfo screenshots.

## [0.1.0] - 2026-09-06

- Initial release.
