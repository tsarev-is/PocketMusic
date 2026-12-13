# Pocket Music

A music player for Android that keeps your collection on the phone and finds what is missing in it. Built with [Avalonia](https://avaloniaui.net/) and .NET. The interface is in English and Russian.

Requires Android 14 or newer (arm64).

## Features

- Plays MP3, AAC (M4A), FLAC, Opus and Vorbis from `Music/PocketMusic`: gapless playback, crossfade, ReplayGain, a ten-band equalizer and synced lyrics.
- Library with artists, albums, folders, ordinary and smart playlists, and offline search that forgives typos and the wrong keyboard layout.
- Search and downloads from YouTube Music, Bandcamp, SoundCloud and Soulseek, and by links from other services.
- Recommendations, mixes and radio computed on the phone from your listening.
- Internet radio and podcasts.
- Android Auto, a home screen widget and a car mode.
- Covers, tags and lyrics from MusicBrainz, Cover Art Archive and LRCLIB.
- Daily backups with an encrypted private part, and a journal of everything the app sent to the network.

## Build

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

A release is signed with `~/.android/pocketmusic-release.keystore` (passwords in `pocketmusic-release.pass` and `pocketmusic-release.keypass` beside it). Without the keystore the build warns and uses the debug key.

To recognise tracks with AcoustID, set the environment variable `AcoustIdClient` to your application key before building.

## Install

```bash
scripts/install-phone.sh [-s <serial>] [--apk <path>]
```

The script builds a release, checks its signature and installs it over the installed app; the data stays. A build signed with the debug key is refused: install it with `adb install`.

On the first start, allow access to `Music/PocketMusic` and put your music into `Music/PocketMusic/Library`.

The app then updates itself from the [releases](https://github.com/tsarev-is/PocketMusic/releases): Settings > About > App update.

## Releases

A push to `dev` builds the solution and runs the smoke tests (`--filter TestCategory=Smoke`). A push to `main` also publishes a release when the version is new: the tag `vX.Y.Z` and `PocketMusic-X.Y.Z.apk`. To release, set `ApplicationDisplayVersion` in `PocketMusic.Android.csproj` and add the version to `CHANGELOG.md`.

The release needs three repository secrets, all from the same key as the installed app, otherwise Android refuses the update:

- `ANDROID_KEYSTORE_BASE64`: `base64 -w0 ~/.android/pocketmusic-release.keystore`
- `ANDROID_KEYSTORE_PASSWORD`: the contents of `~/.android/pocketmusic-release.pass`
- `ANDROID_KEY_PASSWORD`: the contents of `~/.android/pocketmusic-release.keypass`

The secret `ACOUSTID_CLIENT` is optional: the application key of AcoustID.

## Project layout

- `src/PocketMusic.Core`: the logic, without Avalonia and Android
- `src/PocketMusic`: the interface
- `src/PocketMusic.Android`: the Android app
- `src/PocketMusic.Tests`: the tests
- `native/pmaudio`: the audio analysis library in Rust

## License

[MIT](LICENSE). Third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
