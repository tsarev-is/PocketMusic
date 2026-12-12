# Discography fixtures

Small saved response fixtures for the catalog and playlist adapters. Most channel and playlist IDs are synthetic. The
artist-search and flat-playlist fixtures retain the relevant response fields. Tests vary the entries to exercise interrupted
pagination, deluxe editions, coverage limits and duration mismatches without calling a live service.

The Coldplay fixtures retain public fields from live responses. `yt-coldplay-releases.json` keeps the
Moon Music entry from `yt-dlp --flat-playlist -J --playlist-end 4 https://www.youtube.com/@Coldplay/releases`
(2026.12.06). This playlist entry had no thumbnail. `yt-moon-music-browse.json` keeps the first track's
thumbnail from the YouTube Music browse response for `VL` plus that playlist ID.
