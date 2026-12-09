# PocketMusic

Android app on [Avalonia](https://avaloniaui.net/) and .NET.

Requires Android 14 or newer (arm64).

## Build

Requires .NET SDK 10 with the `android` workload, Android SDK 36 and JDK 21.

Projects in `src/`:

- `PocketMusic.Core`: the logic, plain `net10.0` without Avalonia and Android, tested on a PC;
- `PocketMusic`: the Avalonia UI (views, view models);
- `PocketMusic.Android`: the Android host, ports implementation and packaging;
- `PocketMusic.Tests`: NUnit tests.

```bash
cd src
dotnet build PocketMusic.sln
dotnet test PocketMusic.Tests
dotnet publish PocketMusic.Android -c Release
```

The desktop suite can run independently. After a Debug Android build, run its manifest test from `src` against the merged output used for packaging.

```bash
POCKETMUSIC_MERGED_MANIFEST="$PWD/PocketMusic.Android/obj/Debug/net10.0-android/android/AndroidManifest.xml" \
  dotnet test PocketMusic.Tests --no-build --filter FullyQualifiedName=PocketMusic.Tests.DesignResourceTests.BuiltAndroidManifestRequestsNoVibrationPermission
```

A release build is signed with `~/.android/pocketmusic-release.keystore` and the bundle with
`~/.android/pocketmusic-upload.keystore`; without them the build warns and falls back to the debug key.
Logs: `adb logcat -s PocketMusic`.

## Design system gallery

The [component gallery](src/PocketMusic/DesignSystem/Gallery/DesignSystemGalleryView.cs) is available in Debug builds. With a Debug build installed, this command opens the gallery on the selected emulator.

```bash
adb shell am start -n "$(adb shell cmd package resolve-activity --brief com.pocketmusic | tail -1)" --es pm.screen gallery
```

The gallery includes appearance and motion controls, sample artwork, track gestures, sheets, snackbars and accessibility states. Release builds open the normal start view.

## Install on a phone

```bash
scripts/install-phone.sh [-s <serial>] [--apk <path>]
```

The script builds Release (or takes `--apk`) and installs it over the installed app with `adb install -r`,
so the app data stays. Before installing it checks that:

- exactly one device is chosen (`-s <serial>` or `ANDROID_SERIAL` when several are connected), with Android 14+ and `arm64-v8a`;
- the APK certificate SHA-256 equals the owner's key `~/.android/pocketmusic-release.keystore`
  (password in `~/.android/pocketmusic-release.pass`); a debug or any other signature is refused before the install.

The script never uninstalls the app. If the installed build is signed with another key, the update over it is
impossible and the script says so: removing the app is the owner's decision.

Exit codes: `0` installed, `1` arguments or tools, `2` device, `3` build, `4` signature, `5` install refused.
`scripts/install-phone.sh -h` prints the same. Check the script with `shellcheck scripts/*.sh scripts/tests/*.sh`
and `bash scripts/tests/install-phone.test.sh`.

The version code is computed from the version `X.Y.Z` as `X*10000 + Y*100 + Z` (the second and third numbers are at most 99).
The app data is excluded from the Google cloud backup and from the phone-to-phone transfer.

Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE)
