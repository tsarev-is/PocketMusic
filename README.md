# Pocket Music: free music player and downloader for Android

<p align="center">
  <img src="docs/assets/banner.webp" alt="Pocket Music, a free music player for Android: Home with mixes, Now Playing and search">
</p>

<p align="center">
  <b>A free, open source music player for Android that keeps your music on your phone.</b><br>
  It plays your collection, finds and downloads the songs you are missing,<br>
  and makes mixes and radio to your taste right on the phone.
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
  <img src="docs/assets/shots/home.webp" width="24%" alt="Home screen with My Radio, Continue and Mixes for you">
  <img src="docs/assets/shots/player.webp" width="24%" alt="Now Playing screen with the album cover">
  <img src="docs/assets/shots/search.webp" width="24%" alt="Search and download from YouTube Music, SoundCloud, Bandcamp and Soulseek">
  <img src="docs/assets/shots/artist.webp" width="24%" alt="Artist page with the discography">
</p>
<p align="center">
  <img src="docs/assets/shots/albums.webp" width="24%" alt="Library with album covers">
  <img src="docs/assets/shots/mix.webp" width="24%" alt="A mix made from your listening">
  <img src="docs/assets/shots/album.webp" width="24%" alt="Album page">
  <img src="docs/assets/shots/home-light.webp" width="24%" alt="Home screen in the light theme">
</p>

## Why Pocket Music

- **Your music stays yours.** Songs are ordinary files in `Music/PocketMusic`. They play offline, and nothing disappears when a license runs out.
- **Get the songs you are missing.** One search covers YouTube Music, SoundCloud, Bandcamp and Soulseek. Download a track, an album or a whole discography.
- **Music picked for you, without the cloud.** My Radio, mixes, new releases and weekly discoveries are made from your listening on the phone itself.
- **No subscription, no ads, no tracking.** The app is free and open source. Your history and taste never leave the phone.

## Features

**Player**
- MP3, AAC (M4A), FLAC, Opus and Vorbis
- Gapless playback, crossfade, ReplayGain and a ten-band equalizer
- Synced lyrics, sleep timer, home screen widget, Android Auto and a large car mode

**Library**
- Artists, albums, folders, playlists and smart playlists
- Offline search that understands typos and the wrong keyboard layout
- Covers, tags and lyrics from MusicBrainz, Cover Art Archive, LRCLIB and YouTube Music
- Import of your history and playlists from Spotify, YouTube Music, M3U and CSV

**Discover and download**
- Search and downloads from YouTube Music, SoundCloud, Bandcamp and Soulseek
- Links from other music services open the right track
- Follow artists to get their new releases
- A better copy of a song can replace a weak one

**Recommendations**
- My Radio and mixes built from what you play, like and skip
- New releases of your artists and weekly discoveries
- Fresh tracks are received ahead over Wi-Fi, so they play without waiting

**Also inside**
- Internet radio and podcasts
- Share a track with a short link that opens it in Pocket Music
- Daily backups, with the private part encrypted by your password
- A journal of everything the app sent to the internet
- Sync with the desktop client in your own network: music, playlists, mixes, history and the place where you stopped; each of the two also works as a remote control for the music on the other

## Download and install

Pocket Music is not on Google Play. It is installed from an APK file.

1. On a phone with Android 14 or newer, download the APK from the [latest release](https://github.com/tsarev-is/PocketMusic/releases/latest).
2. Open the file. If Android asks, allow your browser or Files app to install apps.
3. Start Pocket Music and give it the `Music/PocketMusic` folder. Put your music into `Music/PocketMusic/Library`, or find new songs in the search.

The app updates itself from the releases: Settings, More, About, App update. Your collection, playlists and settings stay.

## Questions

### Is Pocket Music free?

Yes. It is free and open source under the MIT license, with no ads and no paid features.

### Does it work offline?

Yes. Your collection plays without the internet. The network is needed only to search, download and get new recommendations.

### Where do the recommendations come from?

From your own listening. Pocket Music counts plays, likes and skips on the phone and asks open music databases which artists are similar. It sends no listening history anywhere.

### Which phones are supported?

Android 14 or newer on a 64-bit ARM processor (arm64), which covers most phones from the last few years.

### What languages does it speak?

English and Russian.

### How do I report a bug?

Use “Report a bug” in the app: Settings, More, About. On GitHub it opens a [new issue](https://github.com/tsarev-is/PocketMusic/issues/new/choose) with the version and your device filled in.

## Build from source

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

## Desktop client

The library, playlists, search, mixes, player and lyrics of the app in a window, for 64-bit Linux and Windows. These links always give the latest version:

- Linux: download [PocketMusic-x86_64.AppImage](https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-x86_64.AppImage), allow it to run (`chmod +x`) and open it. It needs a system with glibc 2.35 or newer, such as Ubuntu 22.04 or Debian 12.
- Windows: download and run [PocketMusic-Setup-x64.exe](https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-Setup-x64.exe). It installs the app for you alone and needs no administrator. The file is not signed, so Windows may warn about an unknown publisher: “More info”, “Run anyway”.

The app looks for a new version by itself and shows it on Home; one button downloads and installs it. The same button is in “Settings”, “More”, “About”.

For YouTube and SoundCloud install [yt-dlp](https://github.com/yt-dlp/yt-dlp): the app takes it from `PATH`, on Windows also from its own folder.

To build it yourself, you need only .NET SDK 10, without the Android and Rust tools, and libmpv: the package `mpv` or `libmpv2` on Linux, `libmpv-2.dll` beside the app on Windows.

```bash
cd src
dotnet run --project PocketMusic.Desktop -- --music-folder ~/Music
dotnet publish PocketMusic.Desktop -c Release -r linux-x64 --self-contained   # or -r win-x64
```

Closing the window leaves the app in the tray; “Settings”, “More” changes that and can start it with the system. `--hidden` starts it without a window.

Without `--music-folder` the app asks for the folder. It keeps its data in `~/.local/share/pocket-music`, `~/.config/pocket-music` and `~/.cache/pocket-music` (`XDG_*` variables are respected), on Windows in `%LOCALAPPDATA%\PocketMusic`.

The folder can be changed in the settings. The songs of the former folder then turn grey in the lists and do not play until you choose it again; the app does not touch the files. If the disk with the folder is not connected, the library waits for it.

To bring the library of the phone over, open “Settings”, “Sync with a phone” on the computer and “Settings”, “Sync with a computer” on the phone, and scan the code once. Both devices must be in the same network; the computer listens on port 47816 (or one of the next two, TCP and UDP), so a firewall has to let it in.

After that the two exchange changes by themselves whenever the phone is in the same Wi-Fi and Pocket Music runs on the computer, also from the tray. The same page has switches for every paired device. Without a paired phone the computer listens only while that page is open.

“Audio output” in the player of the phone lists the paired computer: choose it, and the phone becomes the remote control of the music there. The same button in the bottom bar of the desktop client moves the music to the phone, as long as Pocket Music is open there or plays.

| Keys | Action |
| --- | --- |
| Space | play or pause |
| Left, Right | seek by 5 seconds |
| Ctrl+Left, Ctrl+Right | previous, next track |
| Ctrl+Up, Ctrl+Down | volume |
| Ctrl+F, Ctrl+K, / | search |
| Ctrl+1, Ctrl+2, Ctrl+3 | home, search, library |
| Esc, Alt+Left | back |

The right mouse button opens the menu of a row.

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
