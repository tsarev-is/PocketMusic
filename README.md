# Pocket Music: free music player for Android, Linux and Windows

<p align="center">
  <img src="docs/assets/banner.webp" alt="Pocket Music, a free music player, in a window on a computer and on two phones">
</p>

<p align="center">
  <b>A free, open source music player for your phone and your computer.</b><br>
  It plays your files, downloads the songs you are missing and makes mixes to your taste.<br>
  The phone and the computer stay in sync over your own Wi-Fi.
</p>

<p align="center">
  <a href="https://github.com/tsarev-is/PocketMusic/releases/latest"><img src="https://img.shields.io/github/v/release/tsarev-is/PocketMusic?label=Download%20APK&style=for-the-badge&color=3D7BF7" alt="Download APK"></a>
  <a href="https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-x86_64.AppImage"><img src="https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Ftsarev-is%2FPocketMusic%2Fmain%2Fsrc%2FPocketMusic.Desktop%2FPocketMusic.Desktop.csproj&query=%2F%2FVersion&prefix=v&label=Linux&style=for-the-badge&color=3D7BF7" alt="Download for Linux"></a>
  <a href="https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-Setup-x64.exe"><img src="https://img.shields.io/badge/dynamic/xml?url=https%3A%2F%2Fraw.githubusercontent.com%2Ftsarev-is%2FPocketMusic%2Fmain%2Fsrc%2FPocketMusic.Desktop%2FPocketMusic.Desktop.csproj&query=%2F%2FVersion&prefix=v&label=Windows&style=for-the-badge&color=3D7BF7" alt="Download for Windows"></a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Android-14%2B-3DDC84?logo=android&logoColor=white" alt="Android 14 or newer">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT license"></a>
  <a href="https://tsarev-is.github.io/PocketMusic/"><img src="https://img.shields.io/badge/site-tsarev--is.github.io-555" alt="Website"></a>
</p>

## Screenshots

<p align="center">
  <img src="docs/assets/shots/desktop-home.webp" width="49%" alt="Home on a computer with My Radio, mixes and playlists at the side">
  <img src="docs/assets/shots/desktop-player.webp" width="49%" alt="The player on a computer with the lyrics beside the cover">
</p>
<p align="center">
  <img src="docs/assets/shots/home.webp" width="24%" alt="Home on a phone with My Radio, Continue and Mixes for you">
  <img src="docs/assets/shots/player.webp" width="24%" alt="The player on a phone with the album cover">
  <img src="docs/assets/shots/search.webp" width="24%" alt="Search results on a phone with download buttons">
  <img src="docs/assets/shots/sync.webp" width="24%" alt="The sync page on a phone with a paired computer">
</p>

## Why Pocket Music

- **Your music stays yours.** Songs are ordinary files. They play offline, and nothing disappears when a license runs out.
- **One collection on both devices.** The phone and the computer share music, playlists and history by themselves, and each can control the music on the other.
- **Get the songs you are missing.** One search covers YouTube Music, SoundCloud, Bandcamp and Soulseek.
- **Mixes without the cloud.** My Radio, mixes and weekly discoveries are made on your own device.
- **No subscription, no ads, no tracking, no account.**

## Features

**Player**
- MP3, AAC (M4A), FLAC, Opus and Vorbis
- Gapless playback, crossfade, ReplayGain and synced lyrics
- On the phone: a ten-band equalizer, a sleep timer, a widget, Android Auto and a car mode
- Internet radio and podcasts

**Library**
- Artists, albums, folders, playlists and smart playlists
- Offline search that understands typos and the wrong keyboard layout
- Covers, tags and lyrics from MusicBrainz, Cover Art Archive, LRCLIB and YouTube Music
- Import from Spotify, YouTube Music, M3U and CSV

**Discover and download**
- Tracks, albums and whole discographies
- New releases of the artists you follow
- Links from other music services open the right track

**Phone and computer**
- Sync in your own network, encrypted, with no server
- Go on from the same second on the other device
- Remote control in both directions

**Your data**
- Daily backups, with the private part encrypted by your password
- A journal of the services the app called

[All features on the website](https://tsarev-is.github.io/PocketMusic/en/features/)

## Download and install

Pocket Music is not on Google Play. The app finds its new versions by itself.

- **Android 14 or newer, arm64:** download the APK from the [latest release](https://github.com/tsarev-is/PocketMusic/releases/latest) and open it. If Android asks, allow your browser or Files app to install apps.
- **Linux, 64-bit, glibc 2.35 or newer:** download the [AppImage](https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-x86_64.AppImage), allow it to run (`chmod +x`) and open it.
- **Windows, 64-bit:** run the [installer](https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-Setup-x64.exe). It is not signed, so Windows may warn you: “More info”, “Run anyway”.

[Step by step](https://tsarev-is.github.io/PocketMusic/en/guides/install/)

## Desktop client

- For YouTube and SoundCloud install [yt-dlp](https://github.com/yt-dlp/yt-dlp): the app takes it from `PATH`, on Windows also from its own folder.
- [What the app can do on a computer, and its keys](https://tsarev-is.github.io/PocketMusic/en/features/desktop/)
- [How to pair it with the phone](https://tsarev-is.github.io/PocketMusic/en/features/sync/). A firewall has to let in port 47816 or one of the next two, TCP and UDP.
- Options: `--music-folder <path>` sets the folder with music, `--hidden` starts the app in the tray, `--help` lists the rest.
- Data: `~/.local/share/pocket-music`, `~/.config/pocket-music` and `~/.cache/pocket-music` (`XDG_*` variables are respected), on Windows `%LOCALAPPDATA%\PocketMusic`.

## Questions

### Is Pocket Music free?

Yes. It is open source under the MIT license, with no ads and no paid features.

### Does it work offline?

Yes. The network is needed only to search, download, sync and get new recommendations.

### Does the sync need a server or an account?

No. The two devices talk to each other directly in your own network.

### Is there a version for macOS or iPhone?

No, only for Android, Linux and Windows.

### What languages does it speak?

English, German, Polish, Portuguese, Russian, Spanish and Turkish.

### How do I report a bug?

Use “Report a bug” in the app: Settings, More, About. On GitHub it opens a [new issue](https://github.com/tsarev-is/PocketMusic/issues/new/choose) with the version and your device filled in.

## Build from source

### Android app

You need:

- .NET SDK 10 with the `android` workload, Android SDK 36 and JDK 21;
- stable Rust with the targets `aarch64-linux-android` and `x86_64-linux-android`, cargo-ndk 4.1.2 and Android NDK r28 or newer, for the native audio library.

```bash
dotnet workload install android
rustup target add aarch64-linux-android x86_64-linux-android
cargo install cargo-ndk --version 4.1.2 --locked
export ANDROID_NDK_HOME="$ANDROID_HOME/ndk/<version>"

cd src
dotnet build PocketMusic.sln
dotnet test PocketMusic.Tests
dotnet publish PocketMusic.Android -c Release
```

Without Rust the solution still builds in Debug, but no APK is packaged.

To recognise tracks with AcoustID, set the environment variable `AcoustIdClient` to your application key before building.

To install your own build over the installed app, keeping its data:

```bash
scripts/install-phone.sh [-s <serial>] [--apk <path>]
```

The script builds a release, checks its signature and installs it. A build signed with the debug key is refused: install it with `adb install`.

### Linux and Windows app

It needs only .NET SDK 10, without the Android and Rust tools, and libmpv: the package `mpv` or `libmpv2` on Linux, `libmpv-2.dll` beside the app on Windows.

```bash
cd src
dotnet run --project PocketMusic.Desktop -- --music-folder ~/Music
dotnet publish PocketMusic.Desktop -c Release -r linux-x64 --self-contained   # or -r win-x64
```

## Project layout

- `src/PocketMusic.Core`: the logic, without Avalonia and Android
- `src/PocketMusic`: the interface, built with [Avalonia](https://avaloniaui.net/)
- `src/PocketMusic.Android`: the Android app
- `src/PocketMusic.Desktop`: the desktop client for Linux and Windows
- `src/PocketMusic.Tests`: the tests
- `native/pmaudio`: the audio analysis library in Rust
- `site`: the sources of the [website](https://tsarev-is.github.io/PocketMusic/); `python3 site/build.py` builds it into `docs`

## License

[MIT](LICENSE)
