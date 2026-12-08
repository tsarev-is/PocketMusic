# PocketMusic

Android app on [Avalonia](https://avaloniaui.net/) and .NET.

Requires Android 12 or newer.

## Build

Requires .NET SDK 10 with the `android` workload, Android SDK 36 and JDK 21.

```bash
cd src
dotnet test PocketMusic.Tests
dotnet publish PocketMusic.Android -c Release
```

A release build is signed with `~/.android/pocketmusic-release.keystore` and the bundle with
`~/.android/pocketmusic-upload.keystore`; without them the build warns and falls back to the debug key.
Logs: `adb logcat -s PocketMusic`.

Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE)
