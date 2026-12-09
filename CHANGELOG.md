# Changelog

All notable changes to this project are documented in this file.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Changed

- Android 14+ (minSdk 34), explicit target API 36, Avalonia 12.2.1.

### Added

- Collection search: artists, albums, tracks, playlists, folders; transliteration, keyboard layout fix, word forms; recent searches; on-device voice input.
- Library browsing with artist and album pages, editable playlists, pinned items, searchable lists and batch selection.
- M1 settings for playback, storage and finding music on the phone, backups with a private-copy switch and snapshot details, appearance, licenses, and local diagnostics export.
- App shell: tabs, mini player, Now Playing with lyrics, queue sheet and the first-run steps.
- Listening journal, Continue positions per album, playlist and queue, Favorites (♥).
- Background playback with notification, headset and Bluetooth controls, queue, ReplayGain, sleep timer.
- Design system with light and dark themes, artwork accents, accessible music controls, Russian text formatting and a Debug component gallery.

- `scripts/install-phone.sh`: Release build and install over the installed app, only with the owner's signature.
- Version code is computed from the version number.
- App data is excluded from cloud backup and device transfer.
- Collection folder `Music/PocketMusic` with `Library` and `Inbox`, all-files access screen, library scanning with progress, hidden tracks and trash for 30 days.
- Publication journal and recovery after a crash, safe database updates, two-part backup (the private part can be switched off), playlists as M3U8 in `Music/PocketMusic/Playlists/` and restore.
- Import of music through "Share" and "Add files", ZIP archives, and moving or copying found folders on the first launch.

### Fixed

- A compilation without album artist and compilation flag (many artists, one album and year) is one "Various Artists" album, at scan and at import; files already in the library stay where they are, new ones of such a compilation go to `Various Artists/`.

## [0.1.0] — 2026-12-09

### Added

- Project skeleton: Avalonia app for Android 12+ with an empty main screen, light and dark theme following the system.
- Build, tests and release tagging on GitHub Actions.

[0.1.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.1.0
