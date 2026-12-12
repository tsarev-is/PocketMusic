# Test fixtures

## `audio/`

Small audio files (each under 50 KB) for the container, tag and scanner tests. `audio/generate.sh` recreates them
with `ffmpeg` and `mutagen`; `audio/generate.sh --check` verifies them against `audio/SHA256SUMS`.

## `db/library-v1.db`

A library database at schema version 1 with sample data: two artists, a compilation, an album on two discs,
a hidden track, a track in the trash and a missing file. It is the input of future migration tests: a migration to
version 2 and later must open this file and keep its tracks, states and IDs. Schema v1 never changes, so the fixture
is regenerated only when the sample itself must change:

```bash
cd src
dotnet test PocketMusic.Tests --filter "FullyQualifiedName~LibraryV1FixtureTests.Generate"
```

`LibraryV1FixtureTests.Fixture_HasTheSampleRows` checks the row counts.

## Databases of released versions

When a stage is released, the database of the previous release is put into `db/` (`library-v<N>.db`, filled with sample
data by the generator of that release). `SafeMigratorTests.Fixtures_EveryReleasedDatabase_MigratesToTheCurrentSchemaKeepingItsRows`
runs every file of this folder through `SafeMigrator` up to the current schema and compares the row counts of each table.
When playlists, favourites and listening history appear in the schema, the generator is extended to fill them, so the
fixture of that release carries them.

## `SoundCloud/`

Answers of the SoundCloud web API (api-v2) and the page of the site, recorded on 10.12.2026 and anonymised: accounts that
SoundCloud does not verify and that are not the artist or band names the tests use are renamed `uploader N`, full names,
descriptions and avatars are dropped, `track_authorization` is `redacted`, and the key in `app-key.js` is a fake one.
Only the fields the parser reads are kept. `track-block.json` is `track-downloadable.json` with policy `BLOCK` and no
streams (no blocked track was found from the recording network); `home-changed.html` and `app-nokey.js` are written by
hand for the «site changed» case. `user-albums-1.json` and `user-albums-2.json` are `user-albums.json` split into two
pages (the second repeats one release of the first) for the paging of releases. The tests never reach the site.

## `lrclib/` and `musicbrainz/recording-credits-*.json`

Saved answers of LRCLIB (`/api/get`: synced, plain only, instrumental, not found; `/api/search`: several editions, another
master) and of the MusicBrainz recording lookup with relations (with a work, without a work, without relations). The lyrics
in them are invented lines, not the text of a real song. `LrclibClientTests`, `LyricsEnrichmentTests` and `CreditsTests`
read them; no test goes to the network.

## `youtube-player/`

Answers of the player of YouTube Music (`/youtubei/v1/player`, client `WEB_REMIX`), written by hand in the shape InnerTube gives
them: `playabilityStatus`, and in `streamingData` the muxed `18` and the adaptive formats (video `137`, `248`; audio `139`, `140`,
`249`, `250`, `251`, the last two audio ones also with their «stable volume» `isDrc` twins), with `initRange`, `indexRange` and the
peak `bitrate`. `direct.json` has direct addresses, `ciphered.json` only `signatureCipher`, `outside.json` direct addresses outside
the media servers; `login-required.json` and `unplayable.json` are tracks the player does not play. The addresses are made up.

## `youtube-formats/`

Format lists of YouTube videos in the shape the download process prints them (`PMCHECK`: `id`, `live_status`, and per format
`format_id`, `acodec`, `vcodec`, plus `abr` and `ext` for the selector test). They follow the itag layout yt-dlp reports for
YouTube Music tracks (storyboards, video-only streams, the muxed `18`, the audio streams `139`, `249`, `250`, `140`, `251`) and
the «stable volume» twins with the same codec and bitrate and `-drc` in `format_id` (yt-dlp issues 11145 and 14499, seen
10.12.2026). `regular.json` has no `-drc` stream, `mixed.json` has each audio stream with its `-drc` twin, `drc-only.json` has
audio only in `-drc` streams (no muxed format either), `drc-with-muxed.json` has `-drc` audio-only streams next to the regular
muxed `18`, and `no-audio.json` has no audio at all. The lists were written from those reports, not captured
from a live video; when yt-dlp is updated, a captured list replaces them if the marking changed. `LinkFormatTests` reads them.
