# SilverScreen

A GTK 4 / Libadwaita YouTube client for Linux. It resolves YouTube streams natively and plays them through a built-in player (or an external `mpv` window if you prefer).

This is an early alpha. Expect bugs. I build and test this on CachyOS, so other distros might be hit or miss.

It supports personalized feeds but you can also use it without an account. If you sign in, you get access to your Home feed, Subscriptions, and Watch History. if you don't you still can search videos, browse channels, or just paste links directly.  it'll store your session in your system keyring.

It also supports a watch queue, offline downloads, SponsorBlock, comments, likes, dislikes (via Return YouTube Dislike), and Discord Rich Presence.

## Screenshots

<table>
  <tbody>
    <tr>
      <th colspan="2" align="center">Player</th>
    </tr>
    <tr>
      <td colspan="2"><a href="screenshots/Player.webp"><img src="screenshots/Player.webp" alt="Player" /></a></td>
    </tr>
    <tr>
      <th width="50%" align="center">Subscriptions</th>
      <th width="50%" align="center">Channel</th>
    </tr>
    <tr>
      <td><a href="screenshots/Subscriptions.webp"><img src="screenshots/Subscriptions.webp" alt="Subscriptions" /></a></td>
      <td><a href="screenshots/Channel.webp"><img src="screenshots/Channel.webp" alt="Channel" /></a></td>
    </tr>
    <tr>
      <th width="50%" align="center">Description</th>
      <th width="50%" align="center">Comments</th>
    </tr>
    <tr>
      <td><a href="screenshots/Description.webp"><img src="screenshots/Description.webp" alt="Description" /></a></td>
      <td><a href="screenshots/Comments.webp"><img src="screenshots/Comments.webp" alt="Comments" /></a></td>
    </tr>
  </tbody>
</table>

## Installation

Some videos require JavaScript for playback and downloads. The AppImage includes Deno. Other installations can use WebKitGTK’s `jsc` shell. If your distribution doesn’t include it, install Deno or Node.js (`deno` or `nodejs` on Arch) and restart SilverScreen. You only need one runtime.

### Arch Linux (AUR)

Install the precompiled binary package using your AUR helper:

```sh
yay -S silverscreen-bin
# or
paru -S silverscreen-bin
```

Or build the latest git version from source:

```sh
yay -S silverscreen-git
```

### Other Linux Distributions (AppImage)

Grab the latest standalone **AppImage** from the [GitHub Releases](https://github.com/XSilverTH/SilverScreen/releases):

```sh
chmod +x SilverScreen-x86_64.AppImage
./SilverScreen-x86_64.AppImage
```

Comment GIF playback requires Glycin 2 with its GIF and WebP loaders and a working sandbox (Bubblewrap outside Flatpak). On Arch Linux, install `glycin` and `bubblewrap` if they aren't already available.

## Building manually

you'll need .NET 11 SDK, blueprint-compiler, gobject-introspection, clang, glib2, gtk4, libadwaita, webkitgtk-6.0, libsoup3, and mpv (plus `ffmpeg` for muxing/transcoding downloads).

```sh
git clone --recurse-submodules https://github.com/XSilverTH/SilverScreen.git
cd SilverScreen

dotnet publish src/SilverScreen.App/SilverScreen.App.csproj /p:DebugType=None /p:DebugSymbols=false -o publish
```

## Todo

* Posting comments (reading them in the sidebar already works)

* Youtube playlist support

## License

[GPLv3](LICENSE)
