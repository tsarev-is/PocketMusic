# Music link recordings

These are trimmed public responses collected on 2026-12-12 with the cookie-free PocketMusic client and the MusicLinkResolve operation. Tests replay the files offline. JSON retains selected metadata fields, and HTML retains relevant head metadata only. Page scripts, images, nonces, preview URLs and tracking data are omitted.

- Spotify oEmbed and pages for tracks 6dGnYIeXmHdcikdzNNDMm2 and 2fuCquhmrzHpu5xcA1ci9x (joint credit), album 0ETFjACtuP2ADo6LFhL6HN and artist 3WrFJ7ztbogyGnTHbHJFl2.
- US iTunes lookup for track 1369380479, collections 1369379667 and 1097861387, artist 657515 and empty lookup 1097861393.
- Deezer track 3135556, album 302127, artist 27 and missing track 1.
- Shazam pages with canonical IDs 6783768916 (song), 716153185 (album) and 64387566 (artist).
- Yandex Music artist 41052 returned a generic HTML shell with no Open Graph tags on desktop. Album and track pages showed the same behavior. Positive Open Graph cases exercise the tag parser directly. Device behavior is still unverified.
- Release check 12.12.2026, Shazam song 1559523359 (`/song/1559523359/never-gonna-give-you-up-2022-remaster`): `shazam-song-other.html` is the head the app read for that address (another recording, HUGEL & SOLTO, as shown in the app), `apple-song-1559523359.json` the US iTunes lookup of the song ID with the fields the resolver reads. Both are reconstructed from the check's evidence (titles and artists as the Shazam page and the app showed them), not recorded.
- `shazam-song-same-title.html` is made up: a page with the title of song 1559523359 by another artist (Tribute Players), for the case where only the song ID tells the recordings apart.
