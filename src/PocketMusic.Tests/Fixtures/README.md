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
