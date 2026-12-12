# PocketMusic

Android app on [Avalonia](https://avaloniaui.net/) and .NET.

Requires Android 14 or newer (arm64).

## Features

Pocket Music plays the music you keep in the phone's own folder `Music/PocketMusic` (see "Collection"). The interface is in English and Russian (see "Language"); this README names screens by their Russian titles.

- Four tabs: «Главная» (Continue, recently added, Favorites; the gear opens the settings), «Поиск», «Библиотека» and «Загрузки». Tap the mini player or swipe up to open «Сейчас играет». Swipe down to collapse it. Swiping sideways on the title switches tracks.
- «Статистика» on Home shows listening time, counted plays, distinct artists and the top ten artists, albums and tracks. It groups plays by the local day recorded when they started. Previews and imported history are excluded. Hidden tracks still contribute to totals. The «Рекомендации» segment reads weekly counters, the baseline comparison and popularity distributions when the on-device recommendation engine has recorded them. The screen makes no network requests.
- Library: playlists (Favorites ♥ among them), artists, albums, tracks and folders with artist and album pages, sorting, filters, pinned items, batch selection and editable playlists; tracks hidden or moved to the trash stay recoverable.
- In «Библиотека», open «Плейлисты» and choose «Создать умный плейлист» to combine rules, preview the count and duration, and optionally limit the result by tracks, minutes or MB. Random selections change at 04:00 local time and when rules change. The queue keeps the tracks selected when playback starts. «Сохранить копией» makes an ordinary editable playlist. Tempo rules report «Нет данных о темпе» until audio analysis supplies BPM.
- Use «Создать папку» and «В папку…» to group playlists. A folder plays its playlists in display order, keeping repeated tracks. Deleting a folder returns its playlists to the root and offers «Отменить».
- Search: the collection on the phone, with transliteration, keyboard layout fix, typos, recent queries and on-device voice input, and «Найти и скачать» across YouTube Music, Bandcamp, SoundCloud and Soulseek: one card per recording with the state of every source, other copies and filters, previews, downloads and the wishlist (see "Search").
- Downloads: tracks, albums, playlists and artist discographies from YouTube Music or a shared link, in the background, with pause, retry, Wi-Fi only and a notification; the bundled yt-dlp updates itself (see "Downloads" and "yt-dlp runtime").
- To sign in to Soulseek, open «Настройки», then «Источники» and «Soulseek». Search peer folders, choose album copies against a MusicBrainz edition, and resume interrupted transfers in Downloads. Soulseek downloads wait for Wi-Fi by default. Collection sharing is off until confirmed and runs on Wi-Fi while the client is connected.
- Metadata: MusicBrainz identification and Cover Art Archive covers for imported tracks (see "Metadata enrichment").
- Podcasts in «Библиотека» with RSS subscriptions, OPML, optional iTunes search, offline episodes and per-show speed.
- Internet radio: «Библиотека → Радио» finds stations in the public Radio Browser catalog by name, genre and country, keeps favourite and recent stations, adds a station by the address of its stream or playlist, and plays it in the main player (see "Internet radio").
- Privacy: the 30-day journal «Что приложение отправляло» records outbound operations by purpose and service (see "Privacy and outbound requests").
- «Улучшения» under storage settings: a pilot that looks for better copies of a confirmed list of tracks within a daily limit, and marks «Искать лучше в Soulseek» (see "Quality upgrades").
- Now Playing: cover, seek, sleep timer, sound output, track details; synced lyrics follow the current line (a tap seeks, up to five lines can be shared); the queue sheet shows the history and the upcoming tracks, reorders them and saves them as a playlist. Playback goes on in the background with a notification, headset and Bluetooth controls, volume leveling (ReplayGain), a preamp, a ten-band equalizer with a setting for each output, an optional crossfade (albums in order stay gapless) and short fades around pause, skips and seeks.
- Lyrics and credits: the text of a track comes from its tags or, for tracks imported after the install, from LRCLIB (never while music plays; the switch is in «Настройки → Приватность → Внешние сервисы»); «Текст» in a track menu opens it for any track; «О треке» shows the credits from MusicBrainz and the playlists of the track; the search finds lyric lines offline («В текстах») and plays from the found line.
- Recommendations: reactions, reasons («Почему?»), similar artists, and settings for what the app chooses itself, computed on the phone (see "Recommendations").
- Generated lists («Подборки»), a release radar, «Можно скачать», radios, «Умное перемешивание» and «Автопродолжение», made on the phone (see "Generated lists and radio"). «Моё радио», the radios and «Миксы» also play tracks from outside the collection by a stream (see "Tracks from the network").
- «Итоги»: cards and a playlist of every month and of the year, made on the phone, with a picture to share by a press (see "Recaps").
- The Pocket Music home screen widget shows the current track and playback controls. Resize it from 4×1 to 4×2 for a larger cover and ♥. Tap the cover or title to open «Сейчас играет». An empty queue opens «Главная». Play resumes the saved queue after Android reclaims the process.
- Android Auto: the collection, playlists, generated lists, «Моё радио» and voice requests over the collection; only tracks from the network need a connection (see "Android Auto").
- Import: «Поделиться», «Добавить файлы», ZIP archives and the search for music elsewhere on the phone (see "Import").
- Settings: playback, storage (usage, cache, trash, hidden tracks, «Найти музыку на телефоне», «Здоровье библиотеки»), backups, appearance (theme, color from the cover) and about (version, licenses, «Диагностика»: the latest ends of the app and the local log to share).
- Backups: a daily two-part snapshot, restore after a reinstall, playlists as M3U8 (see "Backups, playlists and restore").

## Language

- The interface, notifications, the widget and Android Auto are in English or Russian. The language chosen for Pocket Music in the system settings («Языки приложений», App languages) wins; otherwise the first system language is used when it is English or Russian, and English for any other (a German system with Russian second gets English).
- «Настройки → Оформление → Язык» shows the language («Как в системе: English», «Как в системе: Русский», «English», «Русский») and opens the system choice for Pocket Music.
- A change applies at once: the screen is rebuilt with the same tab, page and «Сейчас играет», the music goes on, and the notification, its channel names, the widget and Android Auto switch too.
- Names the app made (mixes, «Мой год», «Итоги месяца», the mood of the week, the unknown artist) follow the language; names you gave stay as they are. Track titles, artists, genres, lyrics and podcast texts are never translated, and the diagnostic log stays in English.
- Counts, sizes, durations and dates follow the language: «21 трек», «1 ч 12 мин» in Russian, "21 tracks", "1 h 12 min" in English.
- Texts live in `src/PocketMusic/Resources/Strings.resx` (English) and `Strings.ru.resx` (Russian), the core's in `src/PocketMusic.Core/Resources/CoreStrings*.resx`, Android's in `values*/strings.xml`. `scripts/list-ui-literals.sh` lists Russian string literals left in the code; `InterfaceTextTests` fails on any outside `scripts/ui-literal-exceptions.txt`, on a key without both translations or with different placeholders, and on a long dash, arrow or check mark in either language.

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

Test fixtures run in parallel, except the ones with headless UI tests (category `UI`): they run one at a time, since a
process has one headless UI thread. To spread them over `n` processes, set `PM_UI_SHARDS=n` and run each `TestCategory=UI<i>`
filter, plus `TestCategory!=UI`, in its own `dotnet test`.

The desktop suite can run independently. After a Debug Android build, run its manifest test from `src` against the merged output used for packaging.

```bash
POCKETMUSIC_MERGED_MANIFEST="$PWD/PocketMusic.Android/obj/Debug/net10.0-android/android/AndroidManifest.xml" \
  dotnet test PocketMusic.Tests --no-build --filter FullyQualifiedName=PocketMusic.Tests.DesignResourceTests.BuiltAndroidManifestRequestsNoVibrationPermission
```

The Android app runs Mono's serial major garbage collector (`AndroidEnableSGenConcurrent=false`): the concurrent one of .NET 10
can crash the process when the Java GC bridge works during its mark ([dotnet/runtime#138167](https://github.com/dotnet/runtime/issues/138167)).
Switch it back on only when the Mono runtime pack the app ships contains the fix. After a Debug or Release Android build, check
the collector the build packed into the app:

```bash
POCKETMUSIC_ANDROID_OBJ="$PWD/PocketMusic.Android/obj/Debug:$PWD/PocketMusic.Android/obj/Release" \
  dotnet test PocketMusic.Tests --no-build --filter FullyQualifiedName=PocketMusic.Tests.NativeMemoryTests.BuiltAndroidEnvironment_SelectsTheSerialMajorCollector
```

A release build is signed with `~/.android/pocketmusic-release.keystore` and the bundle with
`~/.android/pocketmusic-upload.keystore`; without them the build warns and falls back to the debug key.
Logs: `adb logcat -s PocketMusic`.

### Audio analyzer build

The Android host builds the Rust library in `native/pmaudio` for the APK's selected ABIs. Use stable Rust, cargo-ndk 4.1.2 and NDK r28 or newer. CI uses NDK 29.0.14206865. To reuse a toolchain installed on an external disk, set the directories before building.

```bash
export RUSTUP_HOME=/path/to/external/rust/rustup
export CARGO_HOME=/path/to/external/rust/cargo
export PATH="$CARGO_HOME/bin:$PATH"
export ANDROID_NDK_HOME="$ANDROID_HOME/ndk/29.0.14206865"
cargo ndk --version
rustup target list --installed
```

Android builds need the Rust targets `aarch64-linux-android` and `x86_64-linux-android` for arm64 and emulator packages respectively. Release defaults to arm64. The build checks each native LOAD segment for 16 KB alignment. A Debug solution build without cargo-ndk builds the desktop projects and compiles the Android C# sources. APK packaging requires the native toolchain. Direct Android builds require cargo-ndk.

Desktop tests use a decoder test double. The generated codec fixtures use FFmpeg, ffprobe and LAME. On Linux, run the native measurement tests as well by building the host library from the repository root.

```bash
export CARGO_TARGET_DIR="$PWD/src/obj/pmaudio-host"
cargo test --release --locked --manifest-path native/pmaudio/Cargo.toml
cargo build --release --locked --manifest-path native/pmaudio/Cargo.toml
LD_LIBRARY_PATH="$CARGO_TARGET_DIR/release" POCKETMUSIC_NATIVE_TESTS=1 dotnet test src/PocketMusic.Tests
```

The optional `AcoustIdClient` MSBuild property supplies the application key from a private build environment. Set the environment variable of the same name before building. Without an application key, the app shows «Распознавание AcoustID недоступно в этой версии приложения» and sends no lookup. Owners can enter their separate user key under «Настройки → Приватность → Внешние сервисы → AcoustID». Only the encrypted secret store holds that key.

## Design system gallery

The [component gallery](src/PocketMusic/DesignSystem/Gallery/DesignSystemGalleryView.cs) is available in Debug builds. With a Debug build installed, this command opens the gallery on the selected emulator.

```bash
adb shell am start -n "$(adb shell cmd package resolve-activity --brief com.pocketmusic | tail -1)" --es pm.screen gallery
```

The gallery includes appearance and motion controls, sample artwork, track gestures, sheets, snackbars and accessibility states. Release builds open the normal start view.

«Замер шторки» runs 20 opening and closing cycles for each variant of the sheet and displays the 95th percentile of animation frame intervals. To measure headless rendering costs after a Debug build, run the following from `src`.

```bash
dotnet test PocketMusic.Tests --no-build --filter FullyQualifiedName~SheetProbeTests.CompareHeadlessRenderCosts --logger "console;verbosity=detailed"
```

## yt-dlp runtime

The Android build uses [pinned extractor artifacts](build/extractor.lock) and verifies the hashes, native
library paths, 16 KB ELF and APK alignment, and the final manifest. The app expands Python and compiles the
bundled yt-dlp on first use. Later yt-dlp releases must pass OpenPGP, SHA-256 and a self-test before activation.
The [third-party notices](THIRD-PARTY-NOTICES.md#extractor-runtime-artifacts) list sources and licenses.

Open «Настройки → Источники → yt-dlp». The Debug screen switch also opens this page.

```bash
adb shell am start -n "$(adb shell cmd package resolve-activity --brief com.pocketmusic | tail -1)" --es pm.screen extractor
```

Acquisition stores the version ID from `IExtractorRuntime.PinActiveVersionAsync` in `download_job.engine_version`
and implements `IExtractorVersionReferences` for unfinished jobs. It passes the saved ID to `RunAsync` on resume,
reports extraction outcomes to `RecordExtractionAsync` and uses `CheckForUpdateAsync` for the manual update action.

## Privacy and outbound requests

Open «Что приложение отправляло» and «Внешние сервисы» under «Настройки → Приватность».
Their Debug screen names are `outbound-log` and `external-services` (use the same `--es pm.screen` switch as for the extractor).
The journal shows 30 days of operation names, services, times and outcomes; a stream of a network track has its ID there, a search for candidates the name of the artist. Both snapshot parts omit the journal.
Source credentials live in the app-private encrypted `secrets.bin` under a dedicated Android Keystore alias.
A restored source account needs a new sign-in.

Music link resolution uses the journal operation «Разбор музыкальной ссылки» once per request. A dedicated
cookie-free client sends only the canonical public page or lookup ID to the service of the link. The app extracts
the destination ID from a permitted short-link redirect without following it. Search sources receive the artist and
title. The ISRC stays on the phone with the matched recording and its download provenance.

M2 adapters use `OutboundHttpClientFactory.CreateClient()` and set `OutboundHttpClientFactory.Operation` on each request
to the `OutboundIntent` for the owner's action or import batch. A search trigger that returns no intent makes no request.
Use the same intent and a registry provider when calling `IExtractorRuntime.RunAsync`. A resumed download carries its
original Wi-Fi constraint. Consult `ExternalServices.IsEnabled` before scheduling work for a service. The transport
checks that preference again before sending. The log providers redact diagnostic messages, and the settings
archive also removes paths and channel names when the owner enables that option.

Crash diagnostics live in `files/logs` on the phone: `pm-*.log` (ordinary records, 4 × 864 KB), `crash-*.log`
(unhandled exceptions and earlier exits with their traces, written synchronously and split into parts when large,
2 × 256 KB) and `exits.json` (the latest `ApplicationExitInfo` records, kept for «Диагностика»). Files left larger by an
older version are trimmed at start, so the whole log stays within 4 MB. Every background decode marks its file through
`DecodeGuard` (`MediaCodecDecoder` per opened file, `GuardedMediaVerifier` for download checks) in `files/decode-guard`;
without a durable mark the decode does not run. A mark left by a dead process holds the file back: `DecodeRecovery`
gives a pending analysis «Анализ прервался: приложение закрылось» at start, a download or replacement ends «Проверка
прервалась» and keeps its staged file, and only the owner's retry releases it. An end from outside is no fault of the file: after a force
stop or an update nothing is held, and after the system took the process (`LowMemory` and the like) the analysis and the
sound take the file again, up to three attempts. Register new decode paths through the guard. Never read a `MediaCodec` input buffer after `QueueInputBuffer`.

Cover refreshes capture their permission number when the work starts. Switching off «Обложки из источников»
commits a new number before cancelling queued and active requests. The HTTP boundary validates the permission,
service and destination at each request and redirect. For grant-backed yt-dlp work, the runtime checks permission
at the launch of each of the two processes, resolution and download. Revocation stops the process and discards
partial files. The runtime validates the page and stream addresses reported by yt-dlp, which follows its own redirects.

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

## Car mode on the phone

Open «Режим машины» from the menu of «Сейчас играет» or tap «Включить сейчас» in Settings. Manual mode works
without Bluetooth permission and stays open until you tap «Выйти» or use Back. The screen stays awake while the
controls are visible. «Продолжить» resumes the current queue or the most recent saved item. The other tiles start
«Моё радио» and the first four Library pins. A pin set to open plays its contents here.
The current cover appears below the tiles in portrait and beside them in landscape. With no current track,
the same space shows an album placeholder. Tapping the cover leaves playback as it was.

«Режим машины в машине» is off by default. Turning it on requests Nearby devices access. Confirm a car stereo
or hands-free device once, or use «Отметить машиной» for another connected Bluetooth audio device. A confirmed
car opens the controls when the app is visible. Connecting never launches the app or starts music. Exiting keeps
the controls closed until the next connection. To check this on the phone, switch playback to the phone speaker
while the stereo stays connected. The controls should stay open. Tap «Выйти» and switch back to the stereo.
The controls should stay closed until you disconnect and reconnect the stereo.

The phone remembers each answer by display name and a salted SHA-256 hash of the Bluetooth address. The salt
stays in the installation. Backups keep the equalizer curve and omit the device list and automatic mode setting.
After a restore, enable automatic mode and confirm the stereo again. With access, a confirmed car uses the local journal route `bt_car` and the «Машина»
equalizer profile, initially copied from Bluetooth. Without access, all Bluetooth audio uses `bt_headphones`.

## Home screen widget

Add Pocket Music from the launcher’s widget picker. A Debug launch with the extra `--ez pm.pin-widget true` requests the system pin dialog on supported launchers.

The launcher chooses the larger layout from 110 dp tall. Both layouts share a local cover up to 256 px and follow the system theme. Track, playback and favorite changes refresh the widget in batches of 250 ms. There is no progress timer or scheduled job.

Play and pause use the Media3 media button receiver. Previous and Next use a private receiver that binds a temporary Media3 controller. The playback service restores the queue and saves the new selection before the controller disconnects. The receiver also adds or removes favorites according to the displayed heart, using the same local database as the player.

## Android Auto

Android Auto shows apps that did not come from Google Play only after this, once for each phone:

1. On the phone open «Настройки → Подключённые устройства → Android Auto» (the place differs between phones; the search of the settings finds it).
2. Scroll to «Версия» and touch it, then touch «Версия и информация о разрешениях» ten times and agree to the developer mode.
3. Open the menu ⋮, then «Настройки для разработчиков», and switch on «Неизвестные источники».
4. Disconnect the phone from the car and connect it again. Pocket Music appears among the apps; if it does not, open «Настройка панели запуска»
   in the settings of Android Auto and tick it.

The car shows the tabs «Главная» («Продолжить», «Моё радио» and the generated lists), «Плейлисты» and «Библиотека» («Любимое», «Недавно добавлено»,
«Исполнители», «Альбомы»). A track plays in the list it was touched in. «Включи Сплин в Pocket Music» plays the best result of the local search:
an artist shuffled, an album or a playlist in order, a track. An empty request goes on with the last queue. Only the collection is searched.
Hidden tracks and everything in «Не играть никогда» are left out. In a mix the tracks from the network have the subtitle «Из сети»; while they
cannot play the car does not show them, nor a mix of nothing else.

`PocketMusic.Core/Playback/Car` holds the logic. `CarMediaId` is a media ID that says everything needed to play it, also after a restart;
`CarCatalogue` reads the library, `CarBrowseTree` builds the lists, `CarPlayback` turns an ID or a query into a `QueueContext`.
Android Auto asks for a list whole, so a list longer than 100 items is answered with folders of 100 («А…Г»), and with folders of folders when
even those are more than 100; a browser that asks for pages of
at most 100 gets pages. `LibraryCallback` is the Media3 side. `ControllerPolicy` gives the tree to the app itself, to Android Auto and to the
parts of the system that hold `MEDIA_CONTENT_CONTROL`; any other app, also one with access to the notifications, gets the transport of the current session only. `ArtworkProvider` serves covers at
`content://com.pocketmusic.artwork/<kind>/<id>`; it is not exported, and an address can be read only after the service granted it to Android Auto.
`CarRequests` lets the last wish win when an earlier one is found later, and the files of a list are looked for before the queue is replaced.
The lists of objects are kept until the next write to the library (`LibraryDbWriter.ListeningRevision`); open lists are announced as changed at
most once a second.
The ♥, shuffle and repeat buttons belong to the media session, so the system can show them in the media notification of the phone too.

A Debug build browses its own tree as Android Auto or as a stranger and writes it to logcat:

```bash
adb shell am start -n "$(adb shell cmd package resolve-activity --brief com.pocketmusic | tail -1)" --es pm.car AndroidAuto --es pm.car-query test
adb logcat -s PM_CAR
```

Without a car, the Desktop Head Unit of the Android SDK (`extras/google/auto/desktop-head-unit`) shows the same screens: start the head unit
server in the menu ⋮ of Android Auto, then `adb forward tcp:5277 tcp:5277` and the program.

## Collection

The collection lives in the phone's shared storage, in `Music/PocketMusic/`:

- `Library/`: the music files. The app indexes only this folder; Syncthing or a PC may add, rename and delete files
  here at any time, and the app picks the changes up while running or at the next start. The scanner never writes to
  the files.
- `Inbox/`: incoming files to import.
- `Playlists/`: one `<playlist name>.m3u8` file per playlist of the owner, rewritten by every snapshot (see below).
- `.backup/`: the backup files (see below).

Pocket Music creates these folders before the first-run step «Ваша музыка». Tap «Разрешить папку», then
«Использовать эту папку» and «Разрешить» in the system picker, which opens inside `Music/PocketMusic`.
This grants read and write access to this folder across restarts and updates. Clearing app data or uninstalling
removes the grant and leaves the collection on disk. After upgrading from all-files access, grant the folder once
to use the existing library and backups in place.

Accepted formats, recognised by content, not by extension: MP3, AAC in MP4 (`.m4a`), FLAC, Opus and Vorbis in Ogg,
Opus in WebM. ALAC, WAV, WMA, FLAC in Ogg and other files are skipped and logged with the code `LIB-UNSUPPORTED`;
images are not logged (`cover`, `folder` or `front` `.jpg`/`.png` become the album cover).
Not scanned: files and folders whose names start with `.` (temporary files of publishing and of Syncthing included),
Syncthing's `~syncthing~*.tmp`, and the backup folder `Music/PocketMusic/.backup/`.

The scanner reads MP3 average bitrate from Xing, Info or VBRI. Without frame and byte counts it walks the MPEG frames to measure duration and excludes tags from the audio size. The first scan after upgrading rechecks MP3s in place.

Artist credits in Cyrillic and Latin share one entry when a MusicBrainz ID or a unique alias matches. The daily artist relations lookup requests aliases by MusicBrainz ID under «Похожесть и новые релизы». With no ID, a unique transliteration match is tentative. Conflicting IDs or aliases separate the credits again.

## Import

Files reach the collection in three ways, all through the same publication protocol (nothing is copied into `Library/`
directly):

- «Поделиться» from another app (audio, ZIP; `application/octet-stream` too, because Telegram sends documents without
  a type). The data is copied into the app's private staging folder at once, because the sender's access to it is
  short-lived; the type is then recognised by content.
- «Добавить файлы» in the ⋮ menu of «Библиотека» and on an empty «Главная»: the system file picker, several files at a
  time.
- The first-run step «Где музыка» (and «Найти музыку на телефоне» in the same menu later): the phone is searched for
  audio listed by MediaStore outside the collection and the Android app folders. The query includes visible pending
  rows. Files that Android has not indexed and folders hidden by `.nomedia` can be imported with «Добавить файлы». This step requests «Музыка и аудио». The file picker
  remains available if you decline. A move asks for one system confirmation to delete the originals after publication.

A ZIP archive is unpacked safely: at most 2 000 entries, 8 GB, a compression ratio of 20:1; paths outside the archive,
encrypted and damaged archives are refused. Without the collection folder grant the received files wait in staging
(«N файлов ждут импорта» on the access screen) and are imported after the grant. A file with the same bytes as one
already published is not imported twice.

### Music from the VK data archive

Request the official ZIP at `vk.com/data_protection` and select the music section. Share the downloaded ZIP with
PocketMusic or open «Импорт выгрузок», «Перенести библиотеку», «VK · Архив данных». The app reads music HTML pages
offline. It opens no other sections, follows no links and never signs in to VK. The reader has been tested with
synthetic archives. The current VK export format still needs verification on the owner's phone.

Review playlists and «Мои аудиозаписи» before applying. You can turn off hearts or wishlist additions.
«Пропущено» lists pages and rows the reader could not use. «Отчёт о структуре» shows a redacted description you
can copy locally. The app deletes its private ZIP copy after reading. The open backup keeps the transfer records.
A later transfer adds new items. «Удалить импортированное» removes that transfer's contribution.

VK supplies no audio files or listening history. The result offers a separate action to search for missing tracks
in the existing sources. The usual optional nightly wishlist check also applies.

### Artists from Spotify and YouTube Music

Open «Перенести библиотеку» in «Импорт выгрузок» and select a Spotify account export or a Google Takeout archive.
The phone matches artists against the collection offline. YouTube channels without a match start unchecked.
Open «Исполнители» in the transfer result or «Из Spotify / YouTube Music» under «Библиотека», «Исполнители».
Both open the same local list, with collection artists first. «Убрать из списка» keeps an entry out of later transfers.
Tap «Отменить» to restore it.

Browsing the list makes no requests. When you tap «Подписаться», the first follow asks for confirmation.
MusicBrainz can receive the selected name to identify the artist. Choose between namesakes if prompted.
New subscriptions use «Только в радаре». The daily Wi-Fi check uses the MusicBrainz ID and waits for a choice if
the ID is missing. Removing a transfer preserves subscriptions and their download settings.

## Search

The «Поиск» tab searches the collection on the phone only: artists, albums, tracks, playlists and folders. Nothing is sent over the network, in airplane mode too.

- The index is an SQLite FTS5 index (`track_fts`, `artist_fts`, `album_fts`, `playlist_fts`, `folder_fts`, trigram `name_tri`) created by the `local_search` migration. It is kept current inside every library write transaction and rebuilt in the background (500 tracks per step) after an update that changes the matching rules, after a restore and when it is found damaged; while that runs the screen says «Коллекция ещё индексируется».
- A query is matched as typed, as a transliteration key (`Ляпис Трубецкой` = `Lyapis Trubetskoy`), by word stems (Snowball Russian and Porter), in the other keyboard layout (ЙЦУКЕН ↔ QWERTY), as a substring (from 3 characters) and with typos in artist and album names (from 4). One or two characters match only the start of words. The filter of library lists asks the same index.
- Lyrics are searched in the same `track_fts` table: every line is a row of its own above the rows of names (`SearchSchema.LyricsRowBase`), and its words carry a mark, so a word of a song is never mixed with the same word of a name. «В текстах» finds the words in a row, then within one line; a word that more than 1000 lines hold lists its tracks in library order.
- Every search writes its time to logcat: `adb logcat -s PocketMusic | grep PM_PERF` shows `PM_PERF search <ms> ms chars=<n>`.
- Recent queries (20) and recently opened objects (10) stay on the phone, only in the private part of a backup. «Очистить историю» removes both.
- Voice input uses the recogniser that works on the device in the interface language (`createOnDeviceSpeechRecognizer`); the microphone permission is asked at the first touch of the microphone. Without it, or without an installed offline language, the keyboard opens.

### Find and download

The segment «Найти и скачать» under the field searches YouTube Music (artists, albums and tracks) through the same InnerTube client as album downloads, with the YouTube switch of «Источники». The segment «Коллекция» never touches the network: no HTTP client is created and the outbound journal stays empty. The chosen segment is remembered (`search.mode`). Each segment keeps its own type filter. On restart «Коллекция» starts with «Всё» and the saved online results keep their filter.

The local diagnostics log groups repeated YouTube Music failures over 60 seconds under `SRC-YTM-SEARCH` and `SRC-YTM-CATALOG`. It records the operation, error class, timing, HTTP status and retry delay when available. Search text, names, media IDs and URLs stay out of these entries.

- A new search starts only after an explicit action: typing of 3 or more characters followed by a pause of 500 ms, «Найти» (or the search key of the keyboard), «Найти „…“ в сети» in an empty collection result, and «Найти исполнителя» or «Другой источник» in «Загрузки». Pasted text and voice results wait for «Найти». Music links use the actions below. The four filtered requests of one search (songs, videos, albums, artists) are one row of the journal. A new search without a network shows «Нет сети».
- The type chips are available while the sources search. The source and format menus appear with the results. «Найти» and a search started by «Другой источник» add the query to recents.
- Returning to Search or reopening the app restores the query, results and scroll position without repeating the search. Visible rows and cards load their pictures from the artwork cache or the saved image addresses as they scroll into view. Offline, uncached pictures show placeholders.
- One card per recording: the shown copy is fixed, later copies go to «Другие копии» and a better one only sets «Есть копия лучше». «Скачать» uses the copy the card showed at the tap. The ring, the check and «?» (the choice of a copy) follow the job of «Загрузки». A circled check beside the duration marks a track already in the collection, matched by its download, MBID, or artist, title and length within 3 seconds.
- «Послушать фрагмент» plays the stream in the main player. The queue, the position and the modes are kept in memory and in `preview_snapshot`, the mini player shows «ПРЕВЬЮ» with «Скачать» and «Закрыть превью», and the queue returns to its saved position. It stays paused if you paused the queue or the preview. A preview never enters the listening journal. The address is resolved by yt-dlp (one row «Загрузка» in the journal); when it expires it is resolved once more, then «Фрагмент недоступен».
- «В список желаний» keeps a copy in `external_item` (part of the open backup); «Загрузки» → «Желаемое» downloads it after a search for copies, or asks to choose when several fit.

When a discography comes from YouTube Music, visible cards load release thumbnails from the artist page or channel listing. If the channel lists only a playlist ID and title, the visible card looks up the playlist header or the first track’s thumbnail. Both the resolved address and the image are cached.

On an online album page, tap a track to play its local copy or preview the available stream. The row menu can download one track into the selected edition. The row follows the shared download queue, including when the track downloads as part of the album.

### SoundCloud

SoundCloud is searched next to YouTube Music through the public web API of the site (api-v2); its official API needs
Artist Pro and is not used. «Настройки → Источники → SoundCloud» switches it (on by default), has its own «Только по
Wi-Fi» for its downloads (without it the setting of «Загрузки» applies) and shows its state: «Работает», «Недоступен из
текущей сети», «Не отвечает» or «Ошибка ответа» with the time of the last attempt (table `source_health`, source
`soundcloud`).

- The public key of the web API (`client_id`) is read from the last scripts of `https://soundcloud.com/` and kept in
  `metadata_cache` (`soundcloud-key`). A 401 renews it once, shared by the requests that were refused together, and
  repeats the request once; a second 401 is «не ответил». A page without the key is «SoundCloud изменил сайт». A search
  without a stored key reads it before the time of the source starts. All requests share one client, so connections
  (HTTP/2 where the site speaks it) are reused instead of a TLS handshake per request.
- Requests to one host are 0.5 s apart; a 429, a 5xx or a reset connection waits 1, 2, 4 s… within the time of the
  operation (5 s in the shared search, 60 s for catalogs and previews). A connection that stays broken is «недоступен из
  текущей сети». The state in «Источники» is written once per operation, after its answers were read.
- One search asks tracks, accounts, albums and playlists (20 of each); a Cyrillic query is also sent in Latin letters
  and a track of both answers is shown once; the names of the artists of the collection and their aliases count for the
  officiality. Accounts go to «Исполнители» and open an account page (one virtualized list: releases as cards with
  «есть», tracks page by page, 50 per page, «Аккаунт SoundCloud не найден» for a closed account). An album or playlist
  offers «Скачать альбом» or «Скачать плейлист» (the shared link pipeline) and «Открыть в SoundCloud». An artist without
  an MBID also gets the releases of its SoundCloud account in the discography.
- A copy is «аккаунт исполнителя» (0.7) when SoundCloud verified the account or its name is the artist of the record by
  normalised name and transliteration key; otherwise a reupload (0.2). A Go+ track (policy `SNIP`) or a track closed
  for the region (`BLOCK`) is muted with «Только по подписке SoundCloud» or «Недоступен в вашем регионе», has no
  «Скачать» or «Послушать фрагмент» and is never the best copy of its record.
- «Послушать фрагмент» reads the track again, resolves its best stream to an HLS playlist (Media3 HLS) of the media
  servers of SoundCloud and checks it through the outbound boundary (journal row «Превью»); an address that answers 403
  is resolved once more. The player asks before every request of the stream (child playlists, segments, redirects)
  whether the host is a media server and the source is on; switching SoundCloud off stops its preview.
- Downloads: the app reads the track through api-v2 itself (its policy, its whole duration, its free streams), picks
  the stream by the quality profile (AAC 160, then AAC 96, then MP3 128 of old uploads, HLS first) and gives yt-dlp
  only the address of that media (generic extractor), so the original of the uploader (`tracks/{id}/download`) and the
  snippets are never asked for. yt-dlp without ffmpeg writes an HLS stream of AAC as a fragmented MP4 whose header says
  0 s; the app rewrites it as a plain MP4 (one sample table, the real duration) before the check, so MediaStore and other
  players see the whole track. When the
  uploader allowed the original, the card says «Оригинал автора есть на сайте SoundCloud (нужен вход)» and opens the
  page in the browser; a file shared back with the app is an ordinary import. A file of 25 to 35 s for a longer track
  is a snippet: it is not published and the job ends with «Только по подписке SoundCloud». A deleted track is
  «Удалён или закрыт автором», a region block «Недоступен в вашем регионе», both with «Другой источник». Shared
  SoundCloud links follow the same rules.
- The provenance keeps `SoundCloud:<id>`, the page, the account, the bitrate and `поток · AAC 160`; «О треке» shows
  «SoundCloud · <аккаунт> · дата · поток · AAC 160». The same ID again gives the track that is there, also when two
  addresses of one track are shared (the ID is checked again before the file is published).
- Test fixtures are recorded, anonymised answers in `src/PocketMusic.Tests/Fixtures/SoundCloud`; no test reaches the site.

## Downloads

The «Загрузки» tab (the fourth) shows every download: albums and playlists with their tracks, single tracks and links.
Jobs live in the `download_job` table (migration `0013_acquisition`), so a killed process loses nothing; the table is not
part of backups.

- One executor runs downloads: a user-initiated data transfer job (`DownloadJobService`, job 7003). It is scheduled only
  from the visible app, with the network of the strictest unfinished job (Wi-Fi only when every job asks for it) and the
  expected bytes. Its notification («Загрузки», low importance) has «Пауза» and «Открыть»; without the notification
  permission downloads still run.
- yt-dlp runs as at most two processes; an album or a playlist is one process with the list of its missing indexes
  (`-I`), a single track has its own. Files are written to `noBackupFilesDir/staging/downloads/<job>/` and continue from
  their `.part` after a stop; a new process gets fresh links, and a different format starts the file again.
- Before a start the free space must cover the rest of the file plus max(500 MB, 10 %); it is checked again during the
  download. A downloaded file must decode (first and last seconds) and match the expected length within 3 s.
- Files reach `Library/` only through the publication protocol (kind `download`, provenance `download`/`<source>:<id>`);
  a track already in the collection is not downloaded again, and a file with the same bytes gives the existing track.
- «Другой источник» on a failed download opens the saved candidates when there are alternatives. Otherwise it opens
  «Найти и скачать» and searches for the artist and track, album, or resolved link title. A discography job searches for
  the artist. The failed copy is marked «не скачалась» and appears last in its card. If it is the only copy that matches the
  active source or format filter, the card shows it with that mark. A link without a title opens an empty search.
- At start the jobs are reconciled: a job still scheduled in the system goes on by itself; a job gone from the system
  queue was stopped by the owner («Стоп» in the task manager) and waits for «Продолжить» under the banner
  «Загрузки приостановлены».
- `MaintenanceJobService` also runs automatic work in portions of 50 with a saved cursor (battery not low) and
  defers it when `getThermalHeadroom(30)` reaches 0.9.

### Music links

Share a track, album or artist from Spotify, Apple Music, Deezer, Yandex Music or Shazam to open «Найти и скачать».
PocketMusic reads the public description and searches enabled sources for the track, opens a matching online album,
or opens the artist discography. «Совпадает со ссылкой» marks a confident track match. Choose a copy to download it.
A YouTube Music artist link opens the discography directly. Other YouTube Music links keep the download flow below.

Pasting a music link switches to «Найти и скачать» and reads the description. Tap the card to start the search.
Typing a link waits for a tap before reading it. The saved card reopens without another lookup.
If a service does not answer within eight seconds or returns no description, check the suggested text and tap «Найти»,
or use «Повторить» when the link has no usable text. Yandex Music can return a generic page without metadata,
so including the artist and title in the shared text helps. Playlist transfer from these metadata services is unavailable.
A share with several music links uses the first one and still queues ordinary download links.

### Downloads from a link

Share text containing web links with Pocket Music, or paste a link into «Поиск» and tap «Скачать по ссылке».
A shared text can contain several distinct links. The search card reads the address locally until tapped.
YouTube Music albums and playlists expand into ordered track jobs. Sharing an imported playlist again adds its missing tracks.
Ordinary YouTube channel links offer an explicit artist lookup. For unclassified addresses, collection discovery stops after 100 entries and refuses larger collections. Bandcamp links show their unsupported status locally in M2.

The extractor keeps the original audio container. MP3/AAC from 256 kbps and Opus from 128 kbps take
priority over FLAC, followed by other supported lossy audio. «Подробнее о треке» shows the source,
date, format and officiality and opens the original link. «Настройки → Источники → YouTube» controls
both YouTube hosts and shows their rolling 24-hour success rate.

Migration `0014_link_downloads` extends the existing jobs, playlists and file provenance. Source health
stays on this phone. A metadata adapter can register `IDownloadEnrichment` in the Android host to
receive the library track ID after publication, including recovery of a published file.

## Metadata enrichment

Files imported by downloads, «Поделиться» and `Inbox/` (provenance `download`, `share`, `inbox`) are identified in MusicBrainz
in the background; the scanned collection and files taken by the pickers are never queued. State lives in
`enrichment_item` (migration `0015_metadata_enrichment`) next to the answer cache `metadata_cache`; neither table is part
of backups. Outcomes: pending, found, unavailable, not_found, needs_review, disabled, kept (`file.enrichment_state`
mirrors them as pending, done, partial, failed).

- `EnrichmentWork` is a `MaintenanceBatches` work (portions of 50, cursor, network any). `EnrichmentCoordinator` schedules it
  after an import, when the network returns and when a switch in «Внешние сервисы» is turned on again; playback never
  asks anything (an architecture test guards it).
- All MusicBrainz requests go through `MusicBrainzQueue` (in order, 503 and 429 repeated after 2, 4, 8 and 16 s) and
  `MetadataCache` (a stale answer is shown at once and refreshed). The second between two requests is kept by
  `MusicBrainzSpacing` at the transport, below the outbound audit, so redirect hops are paced too. After an outage the service is
  not asked for 2 minutes (the pause is stored, a reconnect or a restart does not end it), then the waiting files are queued. The User-Agent is
  `PocketMusic/<version> ( <repository address> )`; the address is the `RepositoryUrl` in `PocketMusic.Core.csproj`.
- A sure match (identity 0.85 or more, a gap of 0.1 to the next one) is applied: the library is updated at once and
  `FileRewriter` writes the file through a hidden `.pocketmusic.rewrite` copy, a read-back check and a journal in `enrichment_item`; the copy
  replaces the file in one rename, and an old file is deleted only if it is still the one that was replaced. A kill at any step is settled
  once the volume can be read. A track the player holds is rewritten after it changes. The folder template may move the file; the track keeps its ID.
- The cover policy looks for 1200, 500 and 250 px images from Cover Art Archive. It can upgrade a small cover it
  previously installed. Album details show when a cover comes from another edition.
- The «Обложки из источников» switch under «Внешние сервисы» controls new YouTube Music cover requests. The policy
  checks the album identity and track list before using the image. A download can keep an already cached album image
  with its job. «Хранилище и место → Обложки» shows the missing and small cover counts and can run the same refresh.
- The app keeps the chosen artwork and its provenance separately from the audio. It records the hash of each album
  folder copy and checks that hash before replacing it. Backup restores can recover artwork from the folder or local cache.
- WebM files are identified but their tags stay as they are (ATL does not write them).

## Recommendations

The core lives in `PocketMusic.Core/Recommendations` and works without the network on saved data. A surface asks
`RecommendationService.RecommendAsync`; the answer carries the tracks with their scores and reasons, or says why there are none.
One calculation runs at a time. A newer request for a surface that feeds the queue (a radio, autoplay, smart shuffle) cancels the
older one, whose task then ends with `OperationCanceledException`.

- `Signals/ListenOutcomes` classifies each listen when the journal closes it. `Taste/AffinityStore` keeps the decayed signals of
  every recording in `affinity_cache`; triggers mark the recordings whose signals changed (`affinity_dirty`).
- `Graph` holds the edges between artists: ListenBrainz similarity, MusicBrainz members and collaborations, producers from saved
  credits, labels, and neighbours in the owner's playlists and sessions. With «Похожесть и новые релизы» off only the local edges count.
  Leaving a playlist out or resetting the profile marks the local edges in `graph_stale`; they are found again before the next read.
- `Ranking` filters, scores and arranges the candidates. The same data give the same order; popularity is recorded for diagnostics only.
  The language of a track is the one MusicBrainz gives for its release (`release_language`), otherwise the script of the names.
- `Facets` is the taste by the sound, made of the vectors of «Анализ звучания» (`track_vec`). `FacetStore` divides the liked recordings into
  4 to 24 facets (spherical k-means, the number is the root of half of them, so it takes 32) and keeps them in `taste_facet`, each with a name
  and three examples: once a night, when the edition job makes the mixes, or with the first mixes after a missed night. A reset of the profile
  during the calculation discards it. `Facets.SoundTaste` scores a candidate against the facets of the moment, its nearest rated tracks and the refused
  ones: «Меньше такого» until the owner later does the opposite, «Никогда», and early skips of what the app chose itself. A track without a vector,
  and every track and radio while there are no facets, is ranked by the rules of v1. `SoundSpace` reads one version of the
  models only and brings the facets of an earlier day into the same space. `MoodFilter` holds the limits of the moods, `FacetTuning` the rest.
- `Control` writes the reactions and reads the settings. A surface that keeps a queue ahead rebuilds it on `TasteReactions.Changed`
  and on a changed `recommendations.*` setting.
- `Evaluation/ExposureLog` records what was shown. A surface records queued tracks with `QueuedAsync` and passes the IDs in
  `QueueContext.ExposureIds`. A generated list is a `playlist` with `kind = 'generated'`, the surface in `source`, and
  `reason_json` and `score_json` on its items; its rows are recorded after one second on the screen. `EditionAsync` gives the edition
  and the rows for `QueueContext.ListId` and `ListRows`. An exposure keeps the outcome of the first listen that was not interrupted.
- A surface that offers a track from outside the collection passes the exposure to `NetworkTrackDownloads.DownloadAsync`; the published
  track is credited to it once.
- «Не сейчас» on the playing track skips with `IPlaybackService.SkipForReaction`, not `Next`: the skip itself is no signal.

### Generated lists and radio

Home keeps the generated lists in fixed places. Tap an edition to open it or hold its card to play, shuffle or save it.
Opening or playing it clears «Новый выпуск» for that edition. Saving alone keeps the mark. When an update is late,
the last available edition stays on the shelf. «Продолжить» resumes the exact edition by its issue ID while the library
retains it, even after its temporary playlist expires. A radio tile starts a fresh queue from the same seed.

Tap the play button on «Моё радио» to start immediately, or tap the rest of the card to adjust «Знакомое и новое».
With a model of the sound on the phone, chips under the card and on the page of the radio start it with the tracks of one mood. A second touch
takes the mood off: the current track plays on, and everything may follow. A chip without a fitting track is not shown.
The same slider is in the Home menu alongside «Не учитывать эту сессию». The artist shelf uses positive artist
affinity from the local taste profile. With no history, the radio artwork comes from recently added albums.

`Recommendations/Editions` makes the generated lists. `EditionSchedule` knows the day and hour of each list by the clock of the phone;
`EditionService.RunDueAsync` makes what is missing on a thread of the lowest priority; `EditionGenerators` choose and `EditionComposer`
applies the common rules (at most 30 % of the previous edition, 50 % from a small pool, no edition when nothing is new, quotas, seven
familiar tracks to three less played in a mix, an artist on at most half of the places while others have tracks, no artist twice in a row;
when the pool allows no other order, the tracks of one artist stand in runs as short as they can be and none is dropped).
A mix belongs to one facet of the taste when there are facets, otherwise to a cluster of the graph. A cluster makes a mix of its own with at
least 3 artists and 30 tracks within the quota of 10 per artist (a collaboration counts for each of its artists), a facet with 3 artists and 15 tracks; a smaller cluster joins the suitable one
it shares most graph edges and styles with (or makes no mix without one), up to six suitable facets
are chosen, those with 30 tracks first, and every other facet joins the chosen one whose middle is nearest. A mix shorter than 15 tracks does not come out: its number keeps showing its last edition of at least 15 tracks for
14 days, on Home and in the list; an edition shorter than that is never shown. The first mixes with tracks set `facet_mixes_at` in `taste_state`, so the line about the change is shown once. `generated_issue` keeps the middle of the
facet, so the one nearest to the last middle of a number within 14 days (a cosine of at least 0.8) keeps the number.
`EditionStore` writes an edition whole in one transaction and never changes it. `generated_issue` and `generated_issue_item` keep every
edition for 120 days; only the last three of a list have a `playlist`. The night jobs make an edition from 03:00 (`RunDueAsync(ahead: true)`),
and it is shown from its hour by the clock of the phone. After a flight `FollowZoneAsync` keeps what was out and moves what was not, so a
day never has two editions. «Радар релизов» made before the feed of its day is `provisional`: `RefreshProvisionalAsync` makes it again when
the feed comes before 06:00. `EditionTimer` refreshes the open pages at those hours; the edition on the screen stays.

`release_offer` holds the releases and artists outside the collection, with what the owner did with them (`IReleaseOffers`).
An edition keeps the name of a release as it was then (`offer_json`); the state and the download are shared. The row becomes a track when the
download of the chosen edition has ended whole (`owned_track_id`), not when something of the same title is in the collection.
`FreshReleases` reads the common feed of ListenBrainz once a day in job 7007, and again in the night of the radar, and keeps only the artists of the collection and the graph.
`DiscoveryShelf` is the only part that searches: at night, on an unmetered network, while nothing plays, three requests for a candidate
and 30 for a week (300 with a sound model, see below). `OutboundIntent.BeforeRequest` counts every request a source sends, its repeats too, before it goes out (`discovery_search`). It asks `ICandidateSource` and `IStyleReleases` under `OutboundOperation.DiscoveryCandidates`.

With a sound model on the phone and vectors of what the owner took to in 28 days (`Editions.SoundTaste`), the shelf is chosen by sound
(`DiscoveryShelf.Sound.cs`): up to 100 candidates by the graph, the styles and the novelty in `discovery_candidate` (migration
`0050_discovery_by_sound`), a copy of each, 45 s from the middle of it, its vector, and the ten nearest to the taste and far from what was
refused. It works from 00:00 to 04:00 and writes down every candidate, so a run that is stopped goes on where it was; at 04:00, or when the shelf is
opened later, `SettleLateAsync` makes it of what is known. `CandidateSound` resolves the stream with the resolvers of the previews, `FragmentSource`
loads only the byte ranges or the HLS parts the decoder asks for, and everything goes out through the outbound boundary as
«Кандидаты „Открытий“»: `OutboundIntent.BeginAutomatic` keeps it from looking like a preview of the owner. A fragment is 30 to 45 s around the middle
(`FragmentTuning`): a server without byte ranges, a playlist whose parts make no such window and a stream that cannot be sought in give none, and the
candidate is judged by the graph. Every address that is resolved takes one of the 100 fragments of the week, the second one after an expired link too.
`DiscoveryShelf.Leave` stops what runs, the extractor included, when the night, the Wi-Fi or the consent ends or music starts; a vector that is ready
after 04:00 is not used. The bytes lie in `cache/discovery` until the
fragment is decoded; what a killed process left goes at the next start. The decoder and the models are shared with the analysis of the collection,
which never runs at the same moment. Without a model, or with vectors of another version of it, the shelf is the one of the graph.

The same vectors order the collection: in «Открытия недели» a heard track has `0.5 · cosine + 0.3 · graph + 0.2 · styles`, the others their score of
the graph (in the first weeks, of the artists and the additions), and both are compared by their percentile. `track_vec` outlives a deleted model, so
`EditionService` asks `ICandidateSound.IsReady` and makes these lists, and the order of the tracks, without the sound when there is none; the mixes
follow the facets as long as the vectors are there. `WeekMood` groups the listens of seven days by mood, arousal and valence and names the group
that took most time; «Сейчас подходит» divides the listens of eight weeks into 4 to 24 kinds of sound (`HourFacets`) and takes what is near a kind
with a large share in the same four hours of workdays or weekends; without a model it works from artists and styles alone. `EditionFlow` puts the
tracks of an edition in the order of the smallest steps of energy and tempo, and looks for another order when that one would cost a track. A list
that comes out several times a day has the hour in `issue_date` («2026-12-14T08») and is kept for 14 days; an hour that was missed is made before the next one.

`Recommendations/Endless/EndlessQueue` feeds the queue: three tracks ahead of a radio, ten in the part `QueuePart.Autoplay`. It reads
everything from the queue itself (`RadioSeed.Of(source)`), so it goes on after a restart, and changes only its own part through
`IPlaybackService.Refill`; a refill made for another
`PlaybackQueue.Revision` is dropped and asked for again. For a radio it also prepares what follows if the current track is skipped in its first
30 seconds (`QueueRefill.OnSkip`), so that the player gets a successor that already knows of the skip. It never uses the network; the tracks from the
network it may choose are in the library already (see "Tracks from the network").
The mood of «Моё радио» is a part of its seed (`RadioSeed.Mood`, the number in the ID of the source), so it survives a restart and has its own tile in «Продолжить»;
`QueueRefill.NextSource` takes it off without touching the tracks. The request of a radio carries its tracks so far (`RecommendationRequest.Session`), over which
`FacetBalance` counts the facets, and the lists they were recorded under (`SessionLists`): by them `SeedSound` finds the listens of this radio in the current
session of the journal and moves the seed to what was finished or got a ♥ and away from what was skipped. `Route` is the output of the moment.

`EditionScheduler` arms three jobs for the next night: on the charger (7011, 7012), while idle (7013, 7014; the first to run cancels the other)
and on an unmetered network for the feed and the shelf of the graph (7015, 7016). The shelf by sound has jobs from midnight on an unmetered network, on
the charger (7019, 7020) or while idle (7021, 7022); one that did not finish goes on five minutes later, and one that is
first armed before 04:00 begins at once. «Сейчас подходит» has a job half an hour
before each of its hours on a battery that is not low (7023, 7024). Each has two numbers because Android counts a job that is just ending as
pending: `EditionJobs` arms the next night under the other one. `TimeZoneReceiver` moves the jobs and the editions to another time zone.
`MainActivity` makes up for a missed night when the app comes to the front, but only for editions whose hour has passed.

### Tracks from the network

«Новое из сети» in «Рекомендации» (and as «Поток трека из сети» in «Внешние сервисы») decides when tracks outside the collection may play:
«Wi-Fi и мобильные», «Только Wi-Fi» or «Выключено». `PocketMusic.Core/NetworkTracks` holds the logic, migration `0053_network_tracks` the tables.

- **Identity.** A network track has no row in `track` or `recording`. Its stable ID is `<source>:<id>` (`network_track.id`, and `network_track_id` in the
  queue, the editions and the journal, where exactly one of the two IDs is set). In memory, and where the taste counts by recording, it is the
  negative number `-network_track.num` (`NetworkTrackIds`), and its artist `-network_artist.num` until the collection has that artist. Code that
  takes a track ID must expect a negative one or filter it out.
- **The pool.** `NetworkPoolJob` runs with the shelf «Можно скачать» at night on an unmetered network, under the operation «Кандидаты „Открытий“»: at most 100
  searches a night, by the names of artists of the graph who are not in the collection, the oldest answers first. A track leaves the pool after
  28 days without being offered, also while the search is switched off; «Никогда» keeps it out for good, and out of the mixes that are out already. A radio and a mix choose only from the pool and send nothing.
- **The choice.** `NoveltyShare` holds the share of the slider over a sliding window of ten tracks, half of it from the network, however much of the
  collection is new. New are also the tracks of artists of the collection with fewer than three listens (`TasteTuning.KnownArtistPlays`). Autoplay, smart
  shuffle and the other generated lists stay with the collection.
- **The stream.** `NetworkStreamResolver` asks for the address of the track that plays and of the next one, under `OutboundOperation.NetworkTrackStream`:
  one journal record for a track, with its ID only. For a track the owner waits for, `YouTubeStreamResolver` first asks the player of YouTube
  Music once with the client of the search (`/youtubei/v1/player`, `YouTubeMusicStreamFast`); an answer without a direct audio address, an
  error, 3 s without an answer or a check of the address that brings no audio of a real length leave it to yt-dlp; the record succeeds only
  once an address proved usable. An address lives in memory; an expired or refused one is resolved once more. When the setting or the network forbids
  streams, the extractor, the requests and the transfers under way end at once (`NetworkTrackRefusal`). The player
  gets `pmnet://track/<id>` (`NetworkSources.java`), and the first 15 s of the next track are loaded ahead.
- **The start.** A request or an extraction the owner waits for (`OutboundIntent.Interactive`) takes the next turn of its source: running
  background work goes on, and a background request waits as it leaves until the whole lookup of the owner ends (`OutboundTurns`). A press on
  a track whose address is asked for in the background asks again as the owner, and the background request gives way. Such extractions go to a resident Python that
  has imported yt-dlp once (`ResidentExtractor`); it is started when the app comes to the front, ends after 2 minutes without a command or on
  `OnTrimMemory` (also when the interface is hidden), and a cancelled extraction ends its process. Streams start after 0.75 s of buffer (files of the collection keep the defaults
  of Media3), and the first format is the allowed one with the fewest bytes before the first sound. A touch on the row of a network track or
  its menu asks for the address ahead; the mini player and «Сейчас играет» say «Загружается» from the press to the first sound, a preview
  too while its stream is found. Each start is measured from the command of the owner to the advance of the audio output and writes one
  line `PLAY-NET-START` with the milliseconds of its stages, the way the address was found and its outcome (a pause or another track ends it
  as `left`), without the track;
  `adb shell am start -n "$(adb shell cmd package resolve-activity --brief com.pocketmusic | tail -1)" --es pm.net-start report` writes the
  p50 and p95 of the last 50 starts to the log (each stage over every start that reached it, the time to the sound with a failed start as
  `miss`), `--es pm.net-start reset` forgets them. The command is there in release builds too.
- **Failures.** A silent stream has ten seconds for everything, its requests, another address and the pauses together (`NetworkStreamStall`, and `PlaybackCoordinator` for
  what the owner hears). Without a network no track begins, also one that is in the cache whole. A track that cannot play is passed over with `PlaybackIssue.NetworkUnavailable` and stays in the queue; a radio puts tracks of the
  collection in its place. «Нет сети. Играем из коллекции» is told once a session.
- **The cache.** `NetworkTrackCache` is a Media3 `SimpleCache` in the cache directory, keyed by the track and not by the address. `NetworkCachePolicy` removes what has not played
  for longest, never the current or the next track; «Очистить» spares the current one only. A backup does not contain it.
- **Keeping.** ♥ or «Скачать» queues a usual download (`NetworkTrackKeeper`). A stream that is in the cache whole is copied into staging at the press, and a job that
  waits for no network (7026) finishes it. `NetworkTrackAdoption` then moves the listens, ♥, the reactions, the rows of the editions and of the queue to the track of the collection in one transaction.

A counted play of a radio stands in «Недавно игравшее» under its artist. The pool and its answers go only into the encrypted part of a backup.

### Recaps

`Recommendations/Recaps` makes «Итоги <месяца>» and «Мой <год>» from the listening journal. `RecapSchedule` knows the issues by the clock of
the phone, all at 06:00: on the first of a month the month before, every day of December the year until yesterday, on 1 January the whole year.
`RecapBuilder` counts a period in one pass by the rules of «Статистика» (no imports and previews, hidden tracks only in the minutes); a listen
belongs to the local day it began on. A month below 10 counted listens is one card, a year below 50 has only numbers; neither has a playlist.
`RecapStore` keeps the numbers and IDs in `recap` (migration `0045_listening_recaps`); names are read when a recap opens, so a track hidden
since is not shown. The top tracks are a `playlist` with `kind = 'generated'` and the source `recap.month` or `recap.year`; it is no
recommendation, leaves no exposures, and never shows a hidden track, whatever its filter says. The table goes only into the encrypted part of a
backup, and `RecapService` makes the playlists again after a restore. A merge of duplicates is kept in the recap itself (`RecapEntry.Moved`), so it
survives a backup and can be undone. A recap counted while a listen still went on (`RecapData.Unfinished`) is counted again once it ends. What was
counted before a restore is never written into the restored library (`LibraryDbWriter.Generation`).

`RecapScheduler` arms job 7018 for the next issue, without the network and on a battery that is not low; a recap that could not be made brings the
job back after a growing pause, and a time zone that skips 06:00 runs it at once. When the app comes to the front it also makes every recap
missed since the first listen or the first run with music; until then «Главная» shows the one before with «Обновление задержалось».

`RecapView` shows the cards in a `CardPager` on the color of a cover of the main artist (`CardColor`, at least 4.5:1). «Поделиться картинкой» is the
only way a recap leaves the phone: `RecapCardRenderer` draws the card, `SharedImageFiles` keeps it in a folder of this launch under
`cacheDir/share` until the app is opened again, and the app chosen in the system sheet may read that one file.

To time the count of this year on a debug build, start the main activity with `--ez pm.recap-measure true` and look for «A recap of a year» in
the log.

### Jobs

`RecommendationScheduler` runs three jobs: 7007 updates the graph daily on an unmetered network, 7008 recomputes the taste and its facets daily
and saves the order the ranking and the baseline would give (`rec_guess`), which the weekly comparison is made with, 7009 computes the weekly measures on the charger. The requests contain only MusicBrainz IDs of the library's artists, in the order
in which the saved answers expire. Taste, reactions (except «Никогда»), exposures and measures go only into the encrypted part of a backup.

## Smooth transitions

«Настройки» under «Воспроизведение» has a separate «Плавные переходы» switch, off by default. With it on, the player starts the next track at its first sound and overlaps the outgoing track from its fade or just before its last sound, whichever comes first. The overlap is 12 seconds when tempo and key both match and 3 seconds when both are known and neither matches. When just one matches or either is unknown, the player uses a 6-second overlap with the same silence trimming. It never exceeds a third of the shorter track. Ordered albums, repeat-one, previews and the end-of-track timer keep their usual behavior.

If either track lacks usable timing measurements, the player uses the ordinary file-end crossfade duration, or 4 seconds when «Кроссфейд» is off. Tempo comes from the optional sound model described below. «О треке» shows «Темп» and «Тональность» independently as they become available.

## Audio analysis

After publication, the Android decoder reads each supported file once. The library stores integrated loudness, true peak, gated R128 block counts, a frequency-band observation and a Chromaprint fingerprint for files with measurable gated loudness and at least five seconds of decoded audio. Ordinary files use tagged ReplayGain when available. Calculated gain targets −18 LUFS and takes effect the next time the track starts. Album gain and peak are shared by all tracks of the edition once every active track has a result. Changing membership reuses stored histograms.

The same PCM feeds key detection and a volume envelope for smooth transitions. The analyzer compares chroma with major and minor profiles and accepts a key at confidence 0.5 or above. Each file keeps its own key and timing, even when several copies share a recording. On upgrade, the collection job keeps existing fingerprints, gains and model results. If a sound model is installed and the recording still needs an embedding, the same decode supplies both the transition measurements and the model inputs. It prioritizes the playback queue and generated lists due in the next 24 hours.

Audio decoding waits for the collection folder grant and startup file recovery, while AcoustID can look up stored fingerprints once the database and network are available. New imports can be analyzed on battery. Collection analysis defaults to charging only under «Настройки → Качество и место». Each portion processes up to 25 files or four minutes. Work pauses between files on heat and during playback when recent analysis times exceed the 3.5 s p95 budget. Track details show the outcome and let the owner repeat the analysis.

AcoustID lookup has its own service switch and network job. Downloads and non-local imports are eligible for automatic identification after analysis. Local scans and the existing collection at upgrade wait for «Распознать». A mismatch on a completed download opens track details for review. Fingerprint-based identification updates the catalogue and leaves file tags intact.

Track details use the effective bitrate measured from audio packets and decoded duration. The nominal codec profile is stored separately.

Copy verification compares complete local files in three active-audio windows. Replacement fingerprints stay on the phone. The replacement is measured in staging, and the switch saves the new loudness, recomputes album gain, and assigns the lyric offset to the new file. The player follows the offset of the file that is playing. Candidates that qualify for replacement require owner confirmation while the calibration gate is closed.

The device decoder matrix includes HE-AAC with an early output-format change and a deliberately truncated stream.

### How a track sounds

«Настройки → Рекомендации → Анализ звучания» downloads a set of models by a press (about 35 MB) and then describes every recording on the phone: a vector of the sound, up to five styles, five moods, voice or instrumental, danceability, arousal, valence and the tempo. «О треке» shows «Темп: 124 BPM» and a description such as «Энергичное · С вокалом · Synth-pop, Electro», and the tempo rules of smart playlists use it. Nothing about the music leaves the phone, and the results go only into the encrypted part of a backup.

**The download is off in a normal build.** The licence of the Essentia models is not settled ([notices](THIRD-PARTY-NOTICES.md#sound-models)), and the speed and the quality on the owner's phone are not measured yet. Without the download the app shows nothing of this feature. To build with it:

```bash
dotnet build src/PocketMusic.Android -c Release -p:SoundModelDownload=true
```

- **Files.** The addresses, sizes and SHA-256 are pinned in `DiscogsEffNet.cs`. A file is used only after its hash matches, at the installation and before every portion of work. The mark `installed` is written after all of them matched; files without it are an unfinished download, and «Продолжить» checks them again. The app may ask only the addresses of the set it registers as `IEmbeddingModel`. The files are in `noBackupFilesDir/models/<version>`.
- **One pass.** A new track is decoded once for the loudness, the fingerprint and the models. Recordings analyzed before the model came are heard by a job of their own (7203) under the conditions of the collection analysis.
- **Only the windows.** That job decodes at most 30 parts of a file, about 95 s of a four-minute track (`SoundWindows`): those the models read, with a margin for the resampler. The decoder starts 200 ms before each part. MP3 packets between the parts are passed over without decoding, because the extractor of Android finds a time in an MP3 only to about a second. A file that cannot be read in parts is decoded whole.
- **The cost is the packets.** In our measurements whole files took 0.95 to 1.5 ms a packet to decode on the owner's phone in every format. The file that took 4.5 minutes has FLAC blocks of 34 samples, 216 422 packets instead of some thousands. That the way through MediaCodec costs this time is concluded from these numbers, not measured apart. The extractor of Android should give FLAC decoded already (`audio/raw`); such sound does not go through a codec (`RawPcmStream`), for the loudness as well. The gain is not measured on a device yet.
- **The front end is part of the version.** `native/pmaudio/src/mel.rs` resamples to 16 kHz with the linear converter the model page asks for. Another resampler moves the vector of a track below cosine 0.99, so any change there needs a new `Id` in `DiscogsEffNet.Spec`.
- **Another model** is another `IEmbeddingModel` with its own `SoundModelSpec`. Its rows are written beside the old ones, and the reads (the tempo rules of smart playlists too) switch in one transaction when it has heard the whole collection.
- **Storage.** A vector is 1280 half floats. After 1 000 recordings the app finds 128 directions and keeps every vector in those.
- **Limits.** Thirty windows of 2 s spread over the track give the vector, the middle 30 s give the tempo, and at most the first 15 minutes are heard. A track shorter than 2 s gets no description; one shorter than the 3 s window of arousal and valence is repeated to fill it. A track without a steady beat has no tempo: «О треке» says «Темп не определён», and a tempo rule does not match it.
- **No telemetry.** The official ONNX Runtime sends usage events to Microsoft. The manifest removes its start-up provider, `OnnxRuntimeHost` sets `ORT_DISABLE_TELEMETRY` before the library loads, and the build fails with `PMX010` when the provider is back.

To time it, use a debug build, or a release build with `-p:SoundMeasure=true`, with a model installed, and start the main activity with `--ei pm.sound-measure 200`. The log then has a line `Sound analysis, windows: …` with p50 and p95 of the decoder, the spectrograms, the models and the database in milliseconds, and a line for each format; no line names a track or a file. `--es pm.sound-mode whole` times the first analysis of a track, which decodes the whole file, and `--es pm.sound-mode compare` adds the lowest cosine between the vectors of the windows and of the whole file; a vector below 0.99 is not saved. `fallback` counts the files that were decoded whole although their windows were asked for, and the cosine leaves them out. The measurement switches nothing on; the descriptions it makes are saved as usual.

Besides the host library, the comparison with the reference needs the model files and, for the corpus, the tracks of the reference corpus with `corpus-reference.json`. Tests without their files are skipped.

```bash
LD_LIBRARY_PATH="$CARGO_TARGET_DIR/release" POCKETMUSIC_NATIVE_TESTS=1 \
POCKETMUSIC_SOUND_MODELS=/path/to/models POCKETMUSIC_SOUND_REFERENCE=/path/to/reference \
dotnet test src/PocketMusic.Tests --filter FullyQualifiedName~SoundModelReferenceTests
```

`stereo.sound.json` holds what Essentia 2.1b6 says about `stereo.wav`: eight rows of the spectrogram, the vector and the answers of the heads.

### Desktop references

The desktop references in `tests/data/analysis/` contain 16-second mono 11.025 kHz and stereo 48 kHz extracts of generated audio with their FFmpeg EBU R128 summary and raw fpcalc fingerprint. Acceptance is within 0.1 LU and 0.2 dBTP, with at least 95% of fingerprint bits matching. For Opus true peak, compare measurements on the same Android-decoded PCM. The decoder's treatment of clipped peaks can differ from FFmpeg.

## Library health

The report shows scan progress in a fixed footer so starting or ending a scan leaves the rows in place. While a report loads, its placeholders follow the previous report’s row order and analysis status.

«Настройки → Хранилище и место → Здоровье библиотеки» counts the problems of the collection by category: «Без тегов», «Теги в старой кодировке», «Без обложки», «Возможные дубликаты», «Битые файлы», «Подозрение на апскейл», «Ниже цели качества», «Неподдерживаемые форматы» and «Нет текста». The counts are queries of the library database, so a fix shows as soon as it is saved. Categories that depend on the audio analysis show «проверено N из M» until every file is analyzed.

The scanner records files in `Library/` and `Inbox/` whose container the library does not take (WMA, APE, WAV and others) without making tracks of them; files offered through «Поделиться» or «Добавить файлы» are still skipped by the import. Possible duplicates pair tracks whose durations differ by at most 2 s and whose Chromaprint fingerprints agree in at least 85 % of the bits; two known different editions are never paired. Merging a group moves playlist rows, plays and ♥ to the kept track in one transaction and sends the other copies to the trash, with «Отменить».

«Изменить теги» saves the owner's tags in the library at once and writes them into the file with the safe rewrite of the metadata enrichment (a checked copy, an atomic replacement, the folder template). The write waits while the track plays or while the folder grant is missing; WebM files keep their tags in the library only. The album editor also embeds a cover chosen from the phone (JPEG, at most 1200 px). Migration `0031_library_health` adds the tables of unsupported files, hidden report rows, refused replacement candidates, duplicate merges and report batches.

«Найти копию лучше» opens its own sheet for a track or an album: copies from every enabled source with their format and coverage, checked before they replace the file (a copy that may be another version waits in «Нужна проверка» with the reason and «Послушать новую»). Files sent through «Поделиться» or «Добавить файлы» that improve tracks already in the library wait in the import staging until the owner chooses «Заменить копиями лучше» or «Добавить как новые». «Дополнить альбом» opens the album in the discography with the missing tracks, preferring the source and format of the album's files. «Исправить теги» writes tags that old taggers stored in cp1251 again in Unicode through a checked copy that keeps the audio byte for byte; «Отменить» gives the previous bytes back for a day. Migration `0036_library_health_replace` adds the better-copy jobs, album replacements, held imports and the cp1251 fact and fixes.

## Quality upgrades

«Настройки → Хранилище и место → Улучшения» holds the pilot of the quality upgrades and the Soulseek marks. Both are off until the owner gives a consent of their own.

«Проба улучшений» measures whether a search for better copies without a press is worth its traffic. The owner confirms a list of downloaded tracks below the quality target, then allows the pilot; only the tracks of that list are asked for. Two routes are measured: the album track of YouTube Music instead of the sound of a clip, and a better stream of the same video. The pilot works only while the phone charges on a network without a tariff (Wi-Fi or not), at most 5 tracks and 50 MB a day (calendar days of the phone), and gives way at once to the owner's downloads. It sends nothing before 50 downloads of the owner were measured for the base time to the first playable copy. «Остановить пробу» withdraws the consent: the process stops, partial files go, an unfinished replacement is rolled back, also when the app was killed in between. The report shows the counters and the traffic of each route, both times, and the decision about each route: the thresholds it failed and those without evidence. A route without all the evidence stays off. A closed report ends the pilot and its consent.

A track gets at most three candidates and two looks on both routes; what a search or a look found is kept, so a run that breaks off does not ask again. Temporary failures come back 6 and 24 hours after the first one, within a week, for each route on its own. An HTTP 429 or the bot check of YouTube pauses the whole pilot for a day, or longer when the source names a longer `Retry-After`.

An upgrade is a row of `download_job` with `swap_kind = 'upgrade'`. The queue, its notification and «Загрузки» leave it out; `UpgradePilotWork` runs one step at a time through `DownloadRunner.RunUpgradeAsync` from the JobScheduler job 7010. The bytes of a step are the difference of `TrafficStats` for the app's UID, so they include yt-dlp and its redirects. Other background network work of the app takes turns with the steps through `BackgroundNetwork`. A file the server declares larger than the rest of the day is not started; one of unknown size stops at the limit (at most 1 MB over it) and continues the next day from the same byte. The test of this runs the desktop `yt-dlp` against a local server and is skipped when it is not installed.

The pilot cannot begin while the calibration gate of the copy check is closed: every copy would wait for the owner, so it would spend traffic and measure nothing. Its page says so. `CopyCheckEvidence.Shipped` also holds the run of the labelled hard negatives once it is made.

The journal names the operation and the service of these requests («Улучшение копий · YouTube Music», «Список желаний Soulseek · Soulseek»), never what was asked for.

The Android part of the traffic count (`TrafficStats` with the yt-dlp of the phone, and how fast its process ends at the limit) is checked on a device with a Debug build: serve a WebM of about 20 MB over HTTP without `Content-Length`, with `Content-Type: audio/251` and support for `Range`, from a computer the phone reaches over Wi-Fi, start the app with `--es pm.upgrade-traffic http://<computer>:<port>/track.webm` (`--el pm.upgrade-left <bytes>` changes the 15 MB left), and read the tag `PM_UPG`. `trafficStats` and `counted` must agree within 1 %, the first day must end at most 1 MB over the limit, and `firstReport` of the second day must go on from `partialBefore`.

«Отметки Soulseek» searches the tracks marked «Искать лучше в Soulseek» in «О треке». A search goes out only while the Soulseek client is connected for another reason, not more often than the interval the server tells and not while an upgrade counts its traffic; it never connects the client or keeps it open. A found copy appears under «Нужна проверка» and is downloaded only by «Скачать и заменить». After 50 searches that found a better copy for less than 20 % of the marked tracks searched so far the searches switch off, and the marks stay.

Migration `0039_quality_upgrades` adds the consents, the budget, the pilot, the marks and the measured times. The marks and the states of the tracks are in the open part of a backup; the consents and the measurements stay on the phone.

## Internet radio

«Интернет-радио» under «Внешние сервисы» (or «Включить интернет-радио» in «Библиотека → Радио») is off until «Включить» on the sheet «Что уходит наружу», and off again after a restore. Two operations stand behind it. «Каталог радиостанций» (`RadioCatalog`) sends the text of a search, the genre and the country to the servers of the DNS list `all.api.radio-browser.info` (the list is kept for a day, genres and countries for a week) and loads the HTTPS logos of the stations it showed; no click or vote is reported. «Поток радиостанции» (`RadioStream`) asks the server of the chosen station only while it plays: a pause releases the stream, and the journal names the host. The outbound boundary limits plain HTTP to the chosen radio stream and podcast feed and episode addresses.

A station plays in the main player with «В эфире» and the song of its ICY metadata instead of the seek bar; «следующий» and «предыдущий» step through the favourites, the sleep timer and the equalizer work, and the queue of tracks comes back paused when a track is played or the radio ends. A dropped stream is reconnected after 2, 5 and 10 seconds, then «Станция недоступна · Повторить»; a refusal of the server (4xx) stops at once, «Нет сети» waits for the network. «Радио только по Wi-Fi» keeps stations off mobile networks. A process that is restarted shows the station paused and opens nothing by itself. «В желаемое» puts the artist and the title of the song on air into «Желаемое» with «из радио», without a request.

Listening to a station is not written to the listening journal, so the statistics, recaps and recommendations do not see it. Migration `0048_internet_radio` adds the favourites (`radio_station`, the open part of a backup), the 20 recent stations (`radio_recent`, the encrypted part) and the station of the player (`radio_session`, on the phone only).

## Podcasts

Open «Подкасты» in «Библиотека». The first consent covers «Лента подкаста» for RSS and show artwork and
«Эпизод подкаста» for playback and downloads. Publishers and download counters see the phone's network
address and the requested files. «Добавить по ссылке» accepts RSS. «Подписки OPML» previews imports and
exports titles and feed URLs to `Music/PocketMusic/Playlists/podcasts.opml`.

«Найти подкаст» asks separately for «Поиск подкастов через iTunes». Only «Найти» sends the trimmed text
(up to 200 characters) and the fixed podcast search parameters to `itunes.apple.com`. Leaving the page
clears the query and results. The search loads no artwork. Subscribing reads the publisher's feed.

Opening the section refreshes feeds older than an hour. Pull down to refresh sooner. The separate
«Обновлять подкасты ночью» switch allows job 7025 between 02:00 and 05:00 local time while charging on
unmetered Wi-Fi. Playback interrupts the job. A show with «Скачивать новые» can download up to three
new episodes per night. All three permissions start off. Turning off podcasts revokes both additional
permissions and leaves completed downloads playable.

The owner's downloads use the existing UIDT job 7003. The `podcast_download` queue keeps partial files and
completed audio under the app's private `files/podcasts` directory. The storage settings show the size,
allow deletion and set how long to keep played files (1, 7 or 30 days, or indefinitely). The default is
7 days. The player remembers speed per show, resumes three seconds before the saved point, and marks an
episode played at 95%.

Migration `0051_podcasts` keeps subscriptions in the open backup and listening progress in the encrypted
part. The episode cache, player session and audio downloads stay on the phone. Episodes contribute no
music listening events, recommendations, statistics or recaps.

## Wishlist recheck

«Перепроверять ночью» in «Загрузки → Желаемое» (the same switch as «Перепроверка желаемого» under «Внешние сервисы») searches copies for the wishlist without a press. It is off until «Включить» on the sheet «Что уходит наружу», and off again after a restore. Its operation `WishlistRecheck` sends the artist and the title of an item, then the ID of the chosen copy, to YouTube Music, SoundCloud and Bandcamp; the journal keeps one entry for a night and a service. Plays, ♥, the collection and the search history take no part, neither in the requests nor in the order.

The JobScheduler job 7017 runs `RecheckPass` from 01:00 to 06:00 by the clock of the phone, on a network without a tariff, on the charger and 15 minutes after the last music. A night checks at most 50 items, each item at most once in 7 days (a search by the owner counts), with at most 5 requests or yt-dlp runs a minute to a source (a redirect belongs to its request), each counted where it leaves. «Дневной лимит» ends it: 5 items and 50 MB, or 20 items and 250 MB, the presets of the quality upgrades. An outcome is saved after every item, so a stopped pass goes on with the next one. A source that answers 429 or blocks the request is left for a day, or longer when it names a longer `Retry-After`.

A sure copy is downloaded; a derived version, close variants and an album without all its tracks wait as «Нужен ваш выбор», and «Ни один не подходит» keeps the refused copies out of the next checks. A track in the mode «Копия лучше» takes only a copy that reaches the quality target, also as a replacement for a file of the collection. YouTube Music does not name the format of its results, so the pass looks at the streams of at most two copies first; a copy of an unknown format is only offered. Soulseek is asked only while its client is already connected, and its copies are only offered.

What the owner does during a check (a search, a download, another mode) wins: the outcome of the check is dropped with its copies and counters. A find the day has no room for is kept for the next night.

A find is a row of `download_job` with `origin = 'recheck'`. While it has a `grant_epoch`, only the pass runs it («Продолжится ночью»); a press of the owner takes the number away and makes it an ordinary download. A file whose length is not that of the copy waits in «Нужна проверка». Switching the recheck off cancels the job, the requests and the unfinished downloads; files already downloaded and copies that wait for a choice stay. Migration `0043_wishlist_recheck` adds the consent, the modes, the refused copies, the budget and the outcomes of the last 30 nights.

## Backups, playlists and restore

Once a day (and at the start of the app when the last one is older than 36 hours; «Сделать сейчас» does it on demand) the
app writes a snapshot of its database into `Music/PocketMusic/.backup/`. A snapshot has two parts with one ID:

- `library-<yyyy-MM-dd>.pmbak`: the open part. A compressed SQLite database with the library (tracks, albums, files,
  playlists, favourites, settings). It holds no listening or search history. Anyone who copies the folder can read it.
- `private-<yyyy-MM-dd>.pmenc`: the private part. The listening history, the search history and the «Продолжить»
  positions, encrypted with AES-256-GCM. The key is wrapped by the Android Keystore of the phone (so the nightly job
  needs no password) and by the owner's password (Argon2id, written into the header of the file). The password is set once
  (at least 8 characters, typed twice); a forgotten password cannot be recovered: without it the private parts cannot be
  restored. The private part can be switched off without a password; then a snapshot is the open part alone.

A second snapshot on the same day gets the time in the name (`library-2026-12-09-1430.pmbak`). The last 7 good pairs are
kept. Files are written under hidden names `.<name>.tmp`, checked and then renamed, so a killed process never leaves a
broken file under a real name.

`Music/PocketMusic/Playlists/` holds the playlists of the owner as `.m3u8` files (UTF-8, `#EXTM3U`, `#EXTINF`, paths
relative to the file such as `../Library/Artist/Album/01 - Title.mp3`), so they work after the whole `Music/PocketMusic`
folder is copied to a PC. Playlist folders become subdirectories. The open backup keeps folder assignments and smart
playlist definitions. Restore evaluates those definitions against the restored collection. M3U8 includes a snapshot of a
smart playlist only when both the rules and ordering are independent of listening history. Generated mixes (подборки)
are omitted. The scanner skips this folder.

To keep the backups outside the phone, copy `Music/PocketMusic` (the `.backup` folder is hidden: enable hidden files, or
`adb pull /sdcard/Music/PocketMusic`). With Syncthing, ignore its temporary files by adding `.*.tmp` to `.stignore`;
the app's own `.<name>.tmp` files are removed by the next snapshot.

After a reinstall or on a new phone the first start, once access to the files is granted, offers «Восстановить?» when
`.backup/` holds a snapshot. The restore shows a preview (date, tracks, playlists, files found on the phone), asks for
the password of the private part (a wrong password changes nothing; «Восстановить без истории» skips that part) and
replaces the library; the old database stays as `library.before-restore.db` in the app folder until the next good
snapshot. Rows of files are bound to the files by path, then by hash, so moved files keep their tracks; files that are
missing are shown greyed. Before a database update the app keeps a copy (`library.pre-v<N>.db`) and puts it back if the
update fails; a database made by a newer version of the app is never changed.

Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE)
